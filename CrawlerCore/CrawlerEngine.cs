// <copyright file="CrawlerEngine.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore;

using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using CrawlerCore.AntiBot;
using CrawlerCore.Dedup;
using CrawlerCore.ErrorHandling;
using CrawlerCore.Metrics;
using CrawlerCore.Plugins;
using CrawlerCore.Retry;
using CrawlerCore.Robots;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Events;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using CrawlerFramework.CrawlerCore.Exceptions;
using System.Collections.Concurrent;

/// <summary>
/// 爬虫引擎，负责协调和管理整个爬取任务的执行流程。.
/// </summary>
/// <remarks>
/// <para>CrawlerEngine是整个爬虫框架的核心组件，负责：.</para>
/// <list type="bullet">
/// <item>管理工作线程池，根据队列负载动态调整线程数量</item>
/// <item>协调下载器、解析器和存储提供器的工作流程</item>
/// <item>处理爬虫的启动、暂停、恢复和停止操作</item>
/// <item>管理爬取任务的优先级和执行顺序</item>
/// <item>提供统计信息和状态监控</item>
/// <item>支持反机器人检测和自适应重试策略</item>
/// <item>处理种子URL的添加和初始化</item>
/// <item>监控爬取状态并触发相应事件</item>
/// </list>
/// </remarks>

/// <example>
/// <code>
/// var engine = new CrawlerEngine(scheduler, downloader, parser, storage, logger);
/// await engine.AddSeedUrlsAsync(new[] { "https://example.com" });
/// await engine.StartAsync(5);
/// </code>
/// </example>
public partial class CrawlerEngine : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// 最大历史数据点数量.
    /// </summary>
    private const int MaxHistoryPoints = 50;

    /// <summary>
    /// 单次运行内的内容去重登记表（指纹或"站点+指纹" → 首个 URL）.
    /// </summary>
    private readonly ContentDuplicateTracker duplicateTracker = new();

    /// <summary>
    /// 按分组统计的重复页数：键是命中的站点（全局范围下为 <c>*</c>）.
    /// </summary>
    /// <remarks>
    /// 去重参数一旦按站点可配，"哪个站点吃掉了多少条"就变成必须能看见的东西；
    /// 否则调完阈值只能靠翻日志猜。
    /// </remarks>
    private readonly ConcurrentDictionary<string, int> duplicatesByGroup = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 已经按 robots.txt 的 Crawl-delay 调过速的域名 → 生效的间隔.
    /// </summary>
    /// <remarks>
    /// 只在每域第一次成功读取 robots 后写一次：之后若因反爬被动态加大间隔，
    /// 再重复写会把人家加上去的值打回原样。
    /// </remarks>
    private readonly ConcurrentDictionary<string, TimeSpan> crawlDelayApplied = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 去重策略解析器：把全局设置与站点例外规则解析成每个 URL 适用的参数.
    /// </summary>
    private DedupPolicyResolver dedupPolicyResolver = new(null);

    /// <summary>
    /// 任务调度器，负责管理爬取请求队列和优先级.
    /// </summary>
    private readonly IScheduler scheduler;

    /// <summary>
    /// 下载器，负责从网络获取网页内容.
    /// </summary>
    private readonly IDownloader downloader;

    /// <summary>
    /// 解析器，负责解析下载的内容并提取信息.
    /// </summary>
    private readonly IParser parser;

    /// <summary>
    /// 存储提供器，负责存储爬取结果和元数据.
    /// </summary>
    private readonly IStorageProvider storage;

    /// <summary>
    /// 元数据存储，用于存储爬取任务的元数据（可选）.
    /// </summary>
    private readonly IMetadataStore? metadataStore;

    /// <summary>
    /// 本轮"服务端确认内容没变"（304）的页面数.
    /// </summary>
    private int notModifiedCounter;

    /// <summary>
    /// 日志记录器，用于记录运行时信息和错误.
    /// </summary>
    private readonly ILogger<CrawlerEngine> logger;

    /// <summary>
    /// 工作任务列表，用于存储正在运行的工作线程任务.
    /// </summary>
    private readonly List<Task> workerTasks = [];

    /// <summary>
    /// 暂停信号量，用于控制爬虫暂停和恢复.
    /// </summary>
    private readonly SemaphoreSlim pauseSemaphore = new (1, 1);

    /// <summary>
    /// 自适应线程池配置，用于动态调整工作线程数量.
    /// </summary>
    private readonly int minWorkerCount = 1;

    /// <summary>
    /// 最大工作线程数，用于限制工作线程的最大数量.
    /// </summary>
    /// <remarks>
    /// 启动时按调用方要求的并发数赋值，之后自适应扩容不会越过它。
    /// 早先这里写的是 <c>Environment.ProcessorCount * 4</c>，于是
    /// <c>maxConcurrentTasks</c> 只是"初始线程数"：队列一堆积，并发就被顶到机器上限，
    /// 配置项名不副实（实测配 2 时线程数涨到 6 以上）。
    /// </remarks>
    private int maxWorkerCount = Environment.ProcessorCount * 4;

    /// <summary>
    /// 线程调整间隔，用于定时检查和调整工作线程数量.
    /// </summary>
    private readonly int threadAdjustIntervalMs = 5000;

    /// <summary>
    /// 队列长度历史数据，用于自适应调整阈值.
    /// </summary>
    private readonly ConcurrentBag<int> queueLengthHistory = [];

    /// <summary>
    /// 连续队列偏低的采样次数，用于给缩容加滞回.
    /// </summary>
    private int lowQueueStreak;

    /// <summary>
    /// 自动停止配置.
    /// </summary>
    private readonly bool enableAutoStop; // 是否启用自动停止

    /// <summary>
    /// 任务队列为空超时时间，用于判断是否触发自动停止.
    /// </summary>
    private readonly TimeSpan autoStopTimeout; // 任务队列为空超时时间

    /// <summary>
    /// 用于保护_workerTasks的锁.
    /// </summary>
    private readonly Lock workerTasksLock = new ();

    // 通过构造函数注入的服务

    /// <summary>
    /// 反机器人服务.
    /// </summary>
    private readonly AntiBotDetectionService? antiBotService;

    /// <summary>
    /// 重试策略.
    /// </summary>
    private readonly AdaptiveRetryStrategy? retryStrategy;

    /// <summary>
    /// 错误处理服务.
    /// </summary>
    private readonly IErrorHandlingService? errorHandlingService;

    /// <summary>
    /// Robots.txt解析器.
    /// </summary>
    private readonly RobotsTxtParser? robotsTxtParser;

    /// <summary>
    /// 指标服务.
    /// </summary>
    private readonly ICrawlerMetrics? metrics;

    /// <summary>
    /// 运行期失败账本：记进了死信的终局失败，供 /errors/statistics 与历史计数并列展示.
    /// </summary>
    private readonly Metrics.RunFailureLedger? failureLedger;

    /// <summary>限速冷却登记（哪个域名在等、还要等多久；未注册时为 null，不登记）.</summary>
    private readonly Metrics.RateLimitWaitRegistry? rateLimitWaits;

    /// <summary>
    /// 插件加载器.
    /// </summary>
    private readonly IPluginLoader? pluginLoader;

    /// <summary>
    /// 按类型分类的已加载插件字典.
    /// </summary>
    private readonly Dictionary<PluginType, List<IPlugin>> pluginsByType = [];

    /// <summary>
    /// 插件实例缓存，用于复用插件实例而非每次重新创建.
    /// </summary>
    private readonly Dictionary<Type, ICrawlerComponent> pluginInstanceCache = [];

    /// <summary>
    /// 统计信息更新间隔（毫秒）.
    /// </summary>
    private readonly int statisticsUpdateIntervalMs = 30000; // 默认30秒

    /// <summary>
    /// 保护统计信息的锁.
    /// </summary>
    private readonly Lock statisticsLock = new ();

    /// <summary>
    /// 当前使用的爬取配置.
    /// </summary>
    private AdvancedCrawlConfiguration? currentConfig;

    /// <summary>
    /// 本轮的「可重试状态码」白名单（请求体给的那份；null = 没表态，用配置里的）.
    /// </summary>
    /// <remarks>
    /// 引擎自己也要留一份：worker 判「这条失败该不该投回队列」用的是同一套判据，
    /// 而请求体只推给了 <c>IRetryPolicySink</c>（下载器与 headless 兜底）。若这里不留，
    /// 就会出现「下载器按白名单不重试、引擎按黑名单又投回队列」——两套结论在同一条 URL 上打架。
    /// </remarks>
    private IReadOnlyList<string>? runRetryableStatusCodes;

    /// <summary>
    /// 当前存活的工作线程数（含正在处理请求与空闲轮询的线程）.
    /// </summary>
    private int liveWorkerCount;

    /// <summary>
    /// 目标工作线程数，缩容时下调，为空闲线程退出提供唯一判据.
    /// </summary>
    /// <remarks>
    /// 旧实现用"待移除计数"做减一再加回的操作，每个空闲线程每 500ms 都会消费并归还一次名额，
    /// 导致名额被任意线程抢走、计数抖动；改为比较存活数与目标数后不再需要这套补偿逻辑。
    /// </remarks>
    private int targetWorkerCount;

    /// <summary>
    /// 工作线程 ID 发号器，避免线程动态增删后 ID 重复.
    /// </summary>
    private int nextWorkerId;

    /// <summary>
    /// 取消令牌源，用于取消所有工作线程任务.
    /// </summary>
    private CancellationTokenSource? cancellationTokenSource;

    /// <summary>
    /// 是否正在运行，用于判断爬虫是否正在工作.
    /// 后台统计/监控任务在其它线程读它，标 volatile 避免读到过期值.
    /// </summary>
    private volatile bool isRunning;

    /// <summary>
    /// 启动/停止互斥：两者都持有它，保证"停止"不会插进"启动"中途，
    /// 也不会出现两个启动同时初始化组件、各建一套工作线程.
    /// </summary>
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);

    /// <summary>
    /// 组件是否已由 DisposeAsync 异步释放；为真时同步 Dispose 不再重复释放.
    /// </summary>
    private bool componentsReleased;

    /// <summary>
    /// 是否正在停止。用于让后台统计任务在组件释放前主动退出，避免往已关闭的连接写数据。
    /// </summary>
    private volatile bool isStopping;

    /// <summary>
    /// 当前状态，用于记录爬虫当前的运行状态.
    /// </summary>
    private CrawlerStatus currentStatus = CrawlerStatus.Idle;

    /// <summary>
    /// 启动时间，记录爬虫启动的时间点.
    /// </summary>
    private DateTime startTime;

    /// <summary>
    /// 当前作业ID，用于标识当前运行的作业.
    /// </summary>
    private string? currentJobId = string.Empty;

    /// <summary>
    /// 任务队列为空超时时间，用于判断是否触发自动停止.
    /// </summary>
    private DateTime? queueEmptyStartTime; // 任务队列为空的起始时间

    /// <summary>
    /// 正在处理中的页面数：队列空了不等于干完了，最后一个页面可能还在下载/渲染.
    /// </summary>
    private int inFlightRequests;

    /// <summary>
    /// 线程池监控任务.
    /// </summary>
    private Task? threadMonitoringTask;

    /// <summary>
    /// 统计信息更新任务.
    /// </summary>
    private Task? statisticsUpdateTask;

    /// <summary>
    /// 当前爬取统计信息.
    /// </summary>
    private CrawlStatistics? currentStatistics;

    /// <summary>
    /// 释放所有资源.
    /// </summary>
    private bool disposed = false;

    /// <summary>
    /// 高队列阈值，用于触发增加工作线程.
    /// </summary>
    private int queueThresholdHigh = 50;

    /// <summary>
    /// 低队列阈值，用于触发减少工作线程.
    /// </summary>
    private int queueThresholdLow = 10;

    /// <summary>
    /// Initializes a new instance of the <see cref="CrawlerEngine"/> class.
    /// 初始化 <see cref="CrawlerEngine"/> 类的新实例.
    /// </summary>
    /// <param name="scheduler">任务调度器，负责管理爬取请求队列和优先级.</param>
    /// <param name="downloader">下载器，负责从网络获取网页内容.</param>
    /// <param name="parser">解析器，负责解析下载的内容并提取信息.</param>
    /// <param name="storage">存储提供器，负责存储爬取结果和元数据.</param>
    /// <param name="logger">日志记录器，用于记录运行时信息和错误.</param>
    /// <param name="metadataStore">元数据存储，用于存储爬取任务的元数据（可选）.</param>
    /// <param name="antiBotService">反机器人服务，用于检测和应对反爬机制（可选）.</param>
    /// <param name="retryStrategy">重试策略，用于处理下载失败的情况（可选）.</param>
    /// <param name="errorHandlingService">错误处理服务，用于统一处理各种错误情况（可选）.</param>
    /// <param name="robotsTxtParser">Robots.txt解析器，用于遵守网站的爬取规则（可选）.</param>
    /// <param name="metrics">指标服务，用于收集和报告爬取性能数据（可选）.</param>
    /// <param name="pluginLoader">插件加载器，用于加载和管理爬虫插件（可选）.</param>
    /// <param name="enableAutoStop">是否启用自动停止功能，当任务队列为空时自动停止（默认：true）.</param>
    /// <param name="autoStopTimeout">自动停止超时时间，当任务队列为空超过此时间时自动停止（默认：30秒）.</param>
    /// <param name="failureLedger">运行期失败账本（记进了死信的终局失败；未注册时为 null，不记账）.</param>
    /// <param name="rateLimitWaits">限速冷却登记（429 后整域退避的可见化；未注册时为 null，不登记）.</param>
    public CrawlerEngine(
        IScheduler scheduler,
        IDownloader downloader,
        IParser parser,
        IStorageProvider storage,
        ILogger<CrawlerEngine> logger,
        IMetadataStore? metadataStore = null,
        AntiBotDetectionService? antiBotService = null,
        AdaptiveRetryStrategy? retryStrategy = null,
        IErrorHandlingService? errorHandlingService = null,
        RobotsTxtParser? robotsTxtParser = null,
        ICrawlerMetrics? metrics = null,
        IPluginLoader? pluginLoader = null,
        bool enableAutoStop = true,
        TimeSpan? autoStopTimeout = null,
        Metrics.RunFailureLedger? failureLedger = null,
        Metrics.RateLimitWaitRegistry? rateLimitWaits = null)
    {
        this.scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler), "任务调度器参数不能为空");
        this.downloader = downloader ?? throw new ArgumentNullException(nameof(downloader), "下载器参数不能为空");
        this.parser = parser ?? throw new ArgumentNullException(nameof(parser), "解析器参数不能为空");
        this.storage = storage ?? throw new ArgumentNullException(nameof(storage), "存储提供器参数不能为空");
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger), "日志记录器参数不能为空");
        this.metadataStore = metadataStore;
        this.antiBotService = antiBotService;
        this.retryStrategy = retryStrategy;
        this.errorHandlingService = errorHandlingService;
        this.robotsTxtParser = robotsTxtParser;
        this.metrics = metrics;
        this.pluginLoader = pluginLoader;
        this.failureLedger = failureLedger;
        this.rateLimitWaits = rateLimitWaits;
        this.enableAutoStop = enableAutoStop;
        this.autoStopTimeout = autoStopTimeout ?? TimeSpan.FromSeconds(30);
    }

    // 事件定义

    /// <summary>
    /// 爬取完成事件
    /// </summary>
    public event EventHandler<CrawlCompletedEventArgs>? OnCrawlCompleted;

    /// <summary>
    /// 爬取错误事件
    /// </summary>
    public event EventHandler<CrawlErrorEventArgs>? OnCrawlError;

    /// <summary>
    /// URL发现事件
    /// </summary>
    public event EventHandler<UrlDiscoveredEventArgs>? OnUrlDiscovered;

    /// <summary>
    /// 爬虫状态改变事件
    /// </summary>
    public event EventHandler<CrawlerStatusChangedEventArgs>? OnStatusChanged;

    /// <summary>
    /// Gets 当前状态.
    /// </summary>
    public CrawlerStatus CurrentStatus
    {
        get => this.currentStatus;
        private set
        {
            if (this.currentStatus != value)
            {
                var previousStatus = this.currentStatus;
                this.currentStatus = value;
                this.OnStatusChanged?.Invoke(this, new CrawlerStatusChangedEventArgs
                {
                    PreviousStatus = previousStatus,
                    CurrentStatus = value,
                    Message = $"Status changed from {previousStatus} to {value}",
                });
            }
        }
    }

    /// <summary>
    /// Gets 爬虫运行时间.
    /// </summary>
    public TimeSpan Uptime
    {
        get
        {
            if (this.currentStatus == CrawlerStatus.Running)
            {
                return DateTime.UtcNow - this.startTime;
            }

            return TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Gets a value indicating whether 是否正在运行.
    /// </summary>
    public bool IsRunning => this.isRunning;

    /// <summary>
    /// Gets 当前任务ID.
    /// </summary>
    public string? CurrentJobId => this.currentJobId;

    /// <summary>
    /// Gets 本轮被判成重复的页数.
    /// </summary>
    public int DuplicateCount => this.duplicateTracker.DuplicateCount;

    /// <summary>
    /// Gets 本轮已登记的指纹数.
    /// </summary>
    public int FingerprintCount => this.duplicateTracker.FingerprintCount;

    /// <summary>
    /// Gets 本轮按站点分组的重复页数：全局范围下键固定为 <c>*</c>，按站点分表时是主机名.
    /// </summary>
    /// <remarks>
    /// 去重参数可以按站点配，就必须能看见"哪个站点吃掉了多少条"，
    /// 否则调完阈值只能靠翻日志数行。
    /// </remarks>
    public IReadOnlyDictionary<string, int> DuplicateCountByGroup => this.duplicatesByGroup;

    /// <summary>
    /// 获取指标服务.
    /// </summary>
    /// <returns>指标服务实例.</returns>
    public CrawlerMetrics? GetMetrics()
    {
        return (CrawlerMetrics?)this.metrics;
    }

    /// <summary>
    /// 根据插件类型获取已加载的插件列表.
    /// </summary>
    /// <param name="pluginType">插件类型.</param>
    /// <returns>指定类型的插件列表.</returns>
    private List<IPlugin> GetPluginsByType(PluginType pluginType)
    {
        if (this.pluginsByType.TryGetValue(pluginType, out var plugins) && plugins != null)
        {
            return plugins;
        }

        return [];
    }

    /// <summary>
    /// 获取或创建插件实例，实现插件实例复用.
    /// </summary>
    /// <typeparam name="T">插件接口类型.</typeparam>
    /// <param name="plugin">插件元数据.</param>
    /// <returns>插件实例.</returns>
    private async Task<T> GetOrCreatePluginInstanceAsync<T>(IPlugin plugin)
        where T : class, ICrawlerComponent
    {
        if (!this.pluginInstanceCache.TryGetValue(plugin.EntryPointType, out var instance))
        {
            // 如果缓存中没有实例，创建并初始化一个新实例
            instance = (ICrawlerComponent)Activator.CreateInstance(plugin.EntryPointType) !;
            await instance.InitializeAsync();
            this.pluginInstanceCache[plugin.EntryPointType] = instance;
            this.logger.LogInformation("Created and initialized plugin instance for '{Name}'", plugin.PluginName);
        }

        return (T)instance;
    }

    /// <summary>
    /// 获取统计信息.
    /// </summary>
    /// <returns>包含爬虫状态、运行时间、任务ID、工作线程数、队列长度、已处理URL数量的字典.</returns>
    /// <remarks>
    /// 包含当前状态、运行时间、任务ID、工作线程数、队列长度、已处理URL数量。.
    /// </remarks>
    public Task<Dictionary<string, object>> GetStatisticsAsync()
    {
        var stats = new Dictionary<string, object>
        {
            { "Status", this.currentStatus },
            { "Uptime", this.Uptime },
            { "JobId", this.currentJobId ?? string.Empty },
            { "WorkerCount", this.workerTasks.Count },
            { "QueueLength", this.scheduler.QueuedCount },
            { "InFlight", Volatile.Read(ref this.inFlightRequests) },
            { "ProcessedCount", this.scheduler.ProcessedCount },
        };
        return Task.FromResult(stats);
    }

    /// <summary>
    /// 获取当前爬取状态.
    /// </summary>
    /// <returns>当前爬取状态.</returns>
    /// <remarks>
    /// 包含当前状态、作业ID、启动时间、已发现URL数量、已处理URL数量、错误数量和配置信息。.
    /// </remarks>
    public Task<CrawlState> GetCurrentCrawlStateAsync()
    {
        var state = new CrawlState
        {
            Status = this.currentStatus,
            JobId = this.currentJobId ?? string.Empty,
            StartTime = this.startTime,
            TotalUrlsDiscovered = this.scheduler.QueuedCount + this.scheduler.ProcessedCount, // 从调度器获取实际值
            TotalUrlsProcessed = this.scheduler.ProcessedCount,
            TotalErrors = this.scheduler.ErrorCount, // 从调度器获取错误计数
            Configuration = this.currentConfig ?? new AdvancedCrawlConfiguration(),
        };
        return Task.FromResult(state);
    }

    /// <summary>
    /// 恢复爬虫.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 仅在爬虫当前状态为暂停时有效。.
    /// </remarks>
    public Task ResumeAsync()
    {
        if (!this.isRunning || this.CurrentStatus != CrawlerStatus.Paused)
        {
            return Task.CompletedTask;
        }

        try
        {
            this.pauseSemaphore.Release();
            this.currentStatus = CrawlerStatus.Running;
            this.logger.LogInformation("Crawler resumed");
        }
        catch (SemaphoreFullException)
        {
            // 如果信号量已经释放，忽略
            this.logger.LogWarning("Attempted to resume crawler when not paused");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 暂停爬虫.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 暂停当前运行的爬取任务，允许稍后恢复。.
    /// </remarks>
    public async Task PauseAsync()
    {
        if (!this.isRunning || this.CurrentStatus == CrawlerStatus.Paused)
        {
            return;
        }

        await this.pauseSemaphore.WaitAsync();
        try
        {
            this.CurrentStatus = CrawlerStatus.Paused;
            this.logger.LogInformation("Crawler paused");
        }
        finally
        {
            // 这里不释放信号量，保持暂停状态
        }
    }

    /// <summary>
    /// 添加种子URL.
    /// </summary>
    /// <param name="urls">要添加的种子URL列表.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <summary>
    /// Gets 最近一次 <see cref="AddSeedUrlsAsync"/> 真正被调度器接受的种子条数.
    /// </summary>
    /// <remarks>
    /// 用于把"启动成功"和"实际有活可干"分开：种子全部被拒（已完成/页数预算为 0）时，
    /// 接口不该只回一句"已启动"。
    /// </remarks>
    public int LastSeedAcceptedCount { get; private set; }

    /// <summary>
    /// 添加种子 URL.
    /// </summary>
    /// <param name="urls">种子 URL 集合.</param>
    /// <returns>真正被接受的条数；全被拒时为 0.</returns>
    /// <remarks>
    /// 将种子URL添加到爬取队列中，用于初始化爬取。.
    /// </remarks>
    public async Task<int> AddSeedUrlsAsync(IEnumerable<string> urls)
    {
        // 先校验再入队：非法种子以前会被原样塞进队列，下载器解析失败、重投、进死信，
        // 而 API 早就回了 "started successfully"（谎报成功）。校验器抛 ArgumentException，
        // 控制器把它译成 400 + level:"user"。
        var seedUrls = Validation.SeedUrlValidator.Normalize(urls);
        if (seedUrls.Count == 0)
        {
            this.LastSeedAcceptedCount = 0;
            return 0;
        }

        var seedRequests = seedUrls.Select(url => new CrawlRequest
        {
            Url = url,
            Depth = 0,
            Priority = 10, // 种子URL高优先级
        }).ToList();

        var addedCount = await this.scheduler.AddUrlsAsync(seedRequests);
        this.LastSeedAcceptedCount = addedCount;
        this.logger.LogInformation("Added {AddedCount} seed URLs out of {TotalCount}", addedCount, seedRequests.Count);
        return addedCount;
    }
}
