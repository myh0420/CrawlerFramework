// <copyright file="CrawlerEngine.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore;

using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using CrawlerCore.AntiBot;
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
public class CrawlerEngine : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// 最大历史数据点数量.
    /// </summary>
    private const int MaxHistoryPoints = 50;

    /// <summary>
    /// 自适应阈值调整的灵敏度因子（0.1-1.0）.
    /// </summary>
    private const double AdaptationSensitivity = 0.3;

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
    private readonly int maxWorkerCount = Environment.ProcessorCount * 4;

    /// <summary>
    /// 线程调整间隔，用于定时检查和调整工作线程数量.
    /// </summary>
    private readonly int threadAdjustIntervalMs = 5000;

    /// <summary>
    /// 队列长度历史数据，用于自适应调整阈值.
    /// </summary>
    private readonly ConcurrentBag<int> queueLengthHistory = [];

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
        TimeSpan? autoStopTimeout = null)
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
    /// 获取指标服务.
    /// </summary>
    /// <returns>指标服务实例.</returns>
    public CrawlerMetrics? GetMetrics()
    {
        return (CrawlerMetrics?)this.metrics;
    }

    /// <summary>
    /// 自适应队列阈值管理器，根据历史队列长度数据动态调整高/低队列阈值，实现更智能的线程池调整策略.
    /// </summary>
    /// <remarks>
    /// 该方法通过分析历史队列长度数据，计算平均值和标准差，动态调整队列阈值，使线程池能够更智能地响应不同的负载情况：
    /// <list type="bullet">
    /// <item>收集足够的历史数据点（至少10个）来确保统计分析的可靠性</item>
    /// <item>计算队列长度的平均值、最大值、最小值和标准差</item>
    /// <item>基于平均值和标准差动态调整高/低队列阈值，使阈值能够适应负载的波动</item>
    /// <item>确保阈值在合理范围内（高阈值不超过最大工作线程数的10倍，低阈值不小于1）</item>
    /// <item>限制阈值变化幅度，避免频繁大幅波动（变化幅度不超过当前平均值的30%）</item>
    /// </list>
    /// </remarks>
    private void AdaptiveThresholdManager()
    {
        if (this.queueLengthHistory.Count < 10) // 需要足够的历史数据
            return;

        var history = this.queueLengthHistory.ToArray();
        int currentAvg = (int)history.Average();
        int currentMax = history.Max();
        int currentMin = history.Min();

        // 计算标准差，衡量队列长度的波动
        double variance = history.Select(x => Math.Pow(x - currentAvg, 2)).Average();
        double stdDev = Math.Sqrt(variance);

        // 根据历史数据动态调整阈值
        this.queueThresholdHigh = (int)Math.Max(this.minWorkerCount * 2, currentAvg + (stdDev * 1.5));
        this.queueThresholdLow = (int)Math.Max(5, currentAvg - (stdDev * 0.5));

        // 确保阈值在合理范围内
        this.queueThresholdHigh = Math.Min(this.queueThresholdHigh, this.maxWorkerCount * 10);
        this.queueThresholdLow = Math.Max(this.queueThresholdLow, 1);

        // 限制阈值变化幅度，避免频繁大幅波动
        int maxChange = (int)(currentAvg * AdaptationSensitivity);
        this.queueThresholdHigh = Math.Min(this.queueThresholdHigh, currentAvg + maxChange);
        this.queueThresholdLow = Math.Max(this.queueThresholdLow, currentAvg - maxChange);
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
    /// 开始爬虫（带配置）.
    /// </summary>
    /// <param name="config">高级爬取配置.</param>
    /// <param name="jobId">任务ID.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 开始新的爬取任务，使用提供的高级配置。.
    /// </remarks>
    public async Task StartAsync(AdvancedCrawlConfiguration config, string? jobId = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        this.currentConfig = config;

        // 使用配置中的并发任务数，或默认值
        int workerCount = config.MaxConcurrentTasks > 0 ? config.MaxConcurrentTasks : 5;
        await this.StartAsync(workerCount, jobId);
    }

    /// <summary>
    /// 开始爬虫.
    /// </summary>
    /// <param name="workerCount">并发任务数.</param>
    /// <param name="jobId">任务ID.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 开始新的爬取任务，使用提供的并发任务数。.
    /// </remarks>
    public async Task StartAsync(int workerCount = 5, string? jobId = null)
    {
        // 与 StopAsync 互斥：否则停止可以插进初始化中途（存储已关、工作线程后建），
        // 两个启动也可能各建一套工作线程。
        await this.lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.disposed || this.componentsReleased)
            {
                throw new ObjectDisposedException(nameof(CrawlerEngine));
            }

            if (this.isRunning)
            {
                this.logger.LogWarning("Crawler is already running.");
                return;
            }

            try
            {
                this.isRunning = true;
                this.currentJobId = jobId ?? Guid.NewGuid().ToString();
                this.startTime = DateTime.UtcNow;
                this.CurrentStatus = CrawlerStatus.Running;

                // 初始化组件必须先于写状态：存储未初始化时连接尚未打开，
                // 先写状态会得到 "Connection must be valid and open"（MySQL 实测）
                await this.InitializeComponentsAsync();

                // 保存初始爬取状态
                await this.SaveInitialCrawlStateAsync();

                // 启动工作线程
                this.cancellationTokenSource = new CancellationTokenSource();
                Volatile.Write(ref this.targetWorkerCount, workerCount);
                for (int i = 0; i < workerCount; i++)
                {
                    this.workerTasks.Add(this.WorkerLoopAsync(Interlocked.Increment(ref this.nextWorkerId), this.cancellationTokenSource.Token));
                }

                // 启动线程池监控任务
                this.threadMonitoringTask = Task.Run(() => this.MonitorAndAdjustThreadPoolAsync(this.cancellationTokenSource.Token));

                // 初始化统计信息并启动更新任务
                this.currentStatistics = new CrawlStatistics();
                this.statisticsUpdateTask = Task.Run(() => this.UpdateStatisticsPeriodicallyAsync(this.cancellationTokenSource.Token));

                this.logger.LogInformation("Crawler started with {WorkerCount} workers. Job ID: {JobId}", workerCount, this.currentJobId);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to start crawler");
                this.CurrentStatus = CrawlerStatus.Error;
                this.isRunning = false;
                throw;
            }
        }
        finally
        {
            this.lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 停止爬虫.
    /// </summary>
    /// <param name="saveState">是否保存最终状态.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 停止当前运行的爬取任务，可选是否保存最终状态。.
    /// </remarks>
    public async Task StopAsync(bool saveState = true)
    {
        // 与 StartAsync 互斥：启动进行到一半时来的停止请求会在这里排队，
        // 等启动真正完成后再停，不会出现"存储已关、工作线程才建出来"。
        await this.lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!this.isRunning)
            {
                this.logger.LogWarning("Crawler is not running.");
                return;
            }

            await this.StopCoreAsync(saveState).ConfigureAwait(false);
        }
        finally
        {
            this.lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 停止流程本体。调用方必须先持有 <see cref="lifecycleGate"/>，
    /// 否则 <see cref="DisposeAsync"/> 与 <see cref="StopAsync"/> 会互相等待对方释放。
    /// </summary>
    /// <param name="saveState">是否保存最终状态.</param>
    /// <returns>任务完成时的任务.</returns>
    private async Task StopCoreAsync(bool saveState)
    {
        try
        {
            this.isStopping = true;
            this.CurrentStatus = CrawlerStatus.Stopping;
            this.logger.LogInformation("Stopping crawler...");

            // 取消所有工作线程
            this.cancellationTokenSource?.Cancel();

            // 等待所有工作线程完成
            if (this.workerTasks.Count > 0)
            {
                await Task.WhenAll(this.workerTasks.Select(t => Task.WhenAny(t, Task.Delay(30000))));

                var stuckWorkers = this.workerTasks.Count(t => !t.IsCompleted);
                if (stuckWorkers > 0)
                {
                    this.logger.LogWarning(
                        "{StuckCount}/{TotalCount} workers did not exit within 30s; components will be shut down anyway",
                        stuckWorkers,
                        this.workerTasks.Count);
                }
            }

            // 统计任务必须先退出：它会在后台写存储，若拖到 ShutdownComponentsAsync 之后仍在跑，
            // 就会在已释放的连接上写数据（实测 MySQL 报 "Connection must be valid and open"）
            if (this.statisticsUpdateTask != null)
            {
                try
                {
                    await Task.WhenAny(this.statisticsUpdateTask, Task.Delay(5000));
                }
                catch (Exception ex)
                {
                    this.logger.LogDebug(ex, "Statistics task ended with exception during stop");
                }
            }

            // 保存最终状态
            if (saveState)
            {
                try
                {
                    await this.PersistStatisticsAsync();
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to persist final statistics");
                }

                await this.SaveFinalCrawlStateAsync();
            }

            // 关闭组件
            await this.ShutdownComponentsAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error stopping crawler");
            this.CurrentStatus = CrawlerStatus.Error;
        }
        finally
        {
            this.isRunning = false;
            this.isStopping = false;
            this.CurrentStatus = CrawlerStatus.Idle;
            this.workerTasks.Clear();
            this.cancellationTokenSource?.Dispose();
            this.cancellationTokenSource = null;
            this.logger.LogInformation("Crawler stopped");
        }
    }

    /// <summary>
    /// 定期更新统计信息.
    /// </summary>
    /// <param name="cancellationToken">取消令牌，用于请求停止任务.</param>
    /// <returns>任务完成时的任务.</returns>
    private async Task UpdateStatisticsPeriodicallyAsync(CancellationToken cancellationToken)
    {
        this.logger.LogInformation("Statistics update task started");

        try
        {
            while (!cancellationToken.IsCancellationRequested && !this.isStopping)
            {
                await Task.Delay(this.statisticsUpdateIntervalMs, cancellationToken);

                try
                {
                    await this.UpdateStatisticsAsync();
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to update statistics");
                }
            }
        }
        catch (OperationCanceledException)
        {
            this.logger.LogInformation("Statistics update task canceled");
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error in statistics update task");
        }
    }

    /// <summary>
    /// 更新统计信息.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    private async Task UpdateStatisticsAsync()
    {
        // 已停止或正在停止时不再落库：组件可能已经释放，继续写只会得到 ObjectDisposed/连接已关闭
        if (!this.isRunning || this.isStopping)
        {
            return;
        }

        lock (this.statisticsLock)
        {
            this.currentStatistics ??= new CrawlStatistics();

            // 更新全局统计信息
            this.currentStatistics.TotalUrlsDiscovered = this.scheduler.QueuedCount + this.scheduler.ProcessedCount;
            this.currentStatistics.TotalUrlsProcessed = this.scheduler.ProcessedCount;
            this.currentStatistics.ErrorCount = this.scheduler.ErrorCount;
            this.currentStatistics.SuccessCount = this.scheduler.ProcessedCount - this.scheduler.ErrorCount;
            this.currentStatistics.LastUpdateTime = DateTime.UtcNow;
        }

        // 持久化统计信息
        try
        {
            await this.PersistStatisticsAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to persist statistics");
        }
    }

    /// <summary>
    /// 持久化统计信息.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    private async Task PersistStatisticsAsync()
    {
        lock (this.statisticsLock)
        {
            if (this.currentStatistics == null)
            {
                return;
            }
        }

        try
        {
            // 保存到存储提供器
            await this.storage.SaveStatisticsAsync(this.currentStatistics);

            // 同时更新元数据存储中的爬取状态
            if (this.metadataStore != null)
            {
                var crawlState = await this.GetCurrentCrawlStateAsync();
                crawlState.Statistics = this.currentStatistics;
                await this.metadataStore.SaveCrawlStateAsync(crawlState);
            }

            this.logger.LogDebug("Statistics persisted successfully");
        }
        catch (NotImplementedException)
        {
            // 如果存储提供器不支持保存统计信息，忽略此错误
            this.logger.LogDebug("Storage provider does not support saving statistics");
        }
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
    /// <remarks>
    /// 将种子URL添加到爬取队列中，用于初始化爬取。.
    /// </remarks>
    public async Task AddSeedUrlsAsync(IEnumerable<string> urls)
    {
        var seedUrls = urls ?? [];
        if (!seedUrls.Any())
        {
            return;
        }

        var seedRequests = seedUrls.Select(url => new CrawlRequest
        {
            Url = url,
            Depth = 0,
            Priority = 10, // 种子URL高优先级
        }).ToList();

        var addedCount = await this.scheduler.AddUrlsAsync(seedRequests);
        this.logger.LogInformation("Added {AddedCount} seed URLs out of {TotalCount}", addedCount, seedRequests.Count);
    }

    /// <summary>
    /// 释放所有资源.
    /// </summary>
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 异步释放所有资源：先停爬让工作线程收尾，再释放组件.
    /// </summary>
    /// <returns>释放完成的任务.</returns>
    /// <remarks>
    /// 同步 Dispose 会直接取消令牌并释放信号量，正在执行的请求可能拿到已释放对象；
    /// 容器或 using await 场景应优先走这里。
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        // 整个释放过程持有生命周期锁：既不会和进行中的启动/停止交叉，
        // 也不会出现"先判 isRunning 为假、随后启动把组件又用起来"。
        await this.lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.disposed)
            {
                return;
            }

            try
            {
                if (this.isRunning)
                {
                    await this.StopCoreAsync(saveState: true).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "停止爬虫时发生异常，继续释放资源");
            }

            // 优先异步释放实现了 IAsyncDisposable 的组件（存储、下载器等）
            await DisposeComponentAsync(this.storage).ConfigureAwait(false);
            await DisposeComponentAsync(this.downloader).ConfigureAwait(false);
            await DisposeComponentAsync(this.scheduler).ConfigureAwait(false);
            await DisposeComponentAsync(this.parser).ConfigureAwait(false);

            // 已异步释放过的组件不再走同步 Dispose，避免同一个存储被释放两次
            this.componentsReleased = true;
        }
        finally
        {
            this.lifecycleGate.Release();
        }

        this.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 释放单个组件，异步接口优先于同步接口.
    /// </summary>
    /// <param name="component">待释放的组件.</param>
    /// <returns>释放完成的任务.</returns>
    private static async ValueTask DisposeComponentAsync(object? component)
    {
        if (component is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (component is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <summary>
    /// 释放所有资源.
    /// </summary>
    /// <param name="disposing">是否释放托管资源.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (this.disposed)
        {
            return;
        }

        if (disposing)
        {
            this.pauseSemaphore?.Dispose();
            this.cancellationTokenSource?.Dispose();

            // DisposeAsync 已经按 IAsyncDisposable 释放过组件，这里不能再来一遍
            if (!this.componentsReleased)
            {
                (this.scheduler as IDisposable)?.Dispose();
                (this.downloader as IDisposable)?.Dispose();
                (this.parser as IDisposable)?.Dispose();
                (this.storage as IDisposable)?.Dispose();
                (this.metadataStore as IDisposable)?.Dispose();
                (this.antiBotService as IDisposable)?.Dispose();
                (this.retryStrategy as IDisposable)?.Dispose();
                (this.robotsTxtParser as IDisposable)?.Dispose();
            }

            this.lifecycleGate.Dispose();
        }

        this.disposed = true;
    }

    /// <summary>
    /// 工作线程循环.
    /// </summary>
    /// <param name="workerId">工作线程ID.</param>
    /// <param name="cancellationToken">取消令牌，用于请求停止工作线程.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 工作线程循环，用于持续处理爬取请求。每个工作线程：.
    /// <list type="bullet">
    /// <item>从调度器获取下一个待处理的爬取请求</item>
    /// <item>处理暂停状态，等待恢复信号</item>
    /// <item>执行爬取流程：下载内容、解析内容、存储结果</item>
    /// <item>处理取消请求，安全退出线程</item>
    /// </list>
    /// </remarks>
    private async Task WorkerLoopAsync(int workerId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref this.liveWorkerCount);
        this.logger.LogInformation("Worker {WorkerId} started", workerId);

        // 退出时是否已提前占用了缩容名额（占用时已在 TryReserveWorkerExit 中扣减存活数）
        bool exitSlotConsumed = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (this.CurrentStatus == CrawlerStatus.Paused)
                {
                    try
                    {
                        // 等待恢复信号或取消
                        if (await this.pauseSemaphore.WaitAsync(100, cancellationToken))
                        {
                            this.pauseSemaphore.Release(); // 立即释放，保持运行状态
                            continue;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                // 获取下一个请求
                var request = await this.scheduler.GetNextAsync();
                if (request == null)
                {
                    // 队列为空：只有在存活线程数高于目标数时才退出，避免空闲轮询反复抢名额
                    if (this.TryReserveWorkerExit())
                    {
                        exitSlotConsumed = true;
                        this.logger.LogInformation("Worker {WorkerId} exiting as part of thread reduction", workerId);
                        break;
                    }

                    // 短暂休息后继续检查
                    await Task.Delay(500, cancellationToken);
                    continue;
                }

                // 设置取消令牌
                request.CancellationToken = cancellationToken;

                // 处理请求
                await this.ProcessRequestAsync(request, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            this.logger.LogInformation("Worker {WorkerId} was canceled", workerId);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error in worker {WorkerId}", workerId);
        }
        finally
        {
            if (!exitSlotConsumed)
            {
                Interlocked.Decrement(ref this.liveWorkerCount);
            }

            this.logger.LogInformation("Worker {WorkerId} stopped", workerId);
        }
    }

    /// <summary>
    /// 尝试为当前线程占用一个缩容名额.
    /// </summary>
    /// <returns>true 表示可以退出，且存活线程数已扣减；false 表示仍需继续工作.</returns>
    /// <remarks>
    /// 用 CAS 把"判断存活数大于目标数"和"扣减存活数"合成一步，避免多个空闲线程同时判断通过、
    /// 一次性退出过多线程。
    /// </remarks>
    private bool TryReserveWorkerExit()
    {
        while (true)
        {
            int live = Volatile.Read(ref this.liveWorkerCount);
            int target = Volatile.Read(ref this.targetWorkerCount);

            if (live <= target)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref this.liveWorkerCount, live - 1, live) == live)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 处理单个爬取请求.
    /// </summary>
    /// <param name="request">要处理的爬取请求.</param>
    /// <param name="cancellationToken">取消令牌，用于中断爬取过程.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 处理单个爬取请求的完整流程：.
    /// <list type="bullet">
    /// <item>检查请求是否为空</item>
    /// <item>检查是否超过最大爬取深度</item>
    /// <item>下载网页内容</item>
    /// <item>解析下载的内容，提取信息和新的URL</item>
    /// <item>存储解析后的结果</item>
    /// <item>将新发现的URL添加到爬取队列</item>
    /// <item>记录域名性能数据</item>
    /// <item>触发相应的事件（如URL发现、爬取完成、错误发生等）</item>
    /// </list>
    /// </remarks>
    /// <exception cref="OperationCanceledException">当爬取过程被取消时抛出.</exception>
    private async Task ProcessRequestAsync(CrawlRequest request, CancellationToken cancellationToken)
    {
        if (request == null)
        {
            return;
        }

        this.logger.LogDebug("Processing URL: {Url} (Depth: {Depth})", request.Url, request.Depth);

        try
        {
            // 检查是否超过最大深度
            var crawlConfig = request.Configuration as CrawlConfiguration;
            if (crawlConfig != null && request.Depth > crawlConfig.MaxDepth)
            {
                this.logger.LogDebug("URL {Url} exceeds max depth ({Depth})", request.Url, request.Depth);
                this.metrics?.RecordUrlFailed(request.Url);
                await this.scheduler.CompleteAsync(request);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 下载阶段
            var downloadResult = await this.DownloadContentAsync(request);
            if (downloadResult == null)
            {
                this.logger.LogWarning("Failed to download {Url}", request.Url);
                this.metrics?.RecordUrlFailed(request.Url);
                await this.scheduler.FailAsync(request, "download returned no result");
                return;
            }

            // 下载失败的结果不该继续交给解析器：错误页会被当成正文入库
            if (!downloadResult.IsSuccess)
            {
                var retryable = !HttpStatusPolicy.IsPermanentFailure(downloadResult.StatusCode);
                this.logger.LogWarning(
                    "Download failed for {Url} with HTTP {Status} (retryable: {Retryable})",
                    request.Url,
                    downloadResult.StatusCode,
                    retryable);
                this.metrics?.RecordUrlFailed(request.Url);
                await this.scheduler.FailAsync(
                    request,
                    $"HTTP {downloadResult.StatusCode}: {downloadResult.ErrorMessage}",
                    retryable);
                return;
            }

            // 记录域名性能数据用于动态调整任务优先级
            try
            {
                var domain = new Uri(request.Url).Host;
                this.scheduler.RecordDomainPerformance(domain, downloadResult.DownloadTimeMs, downloadResult.IsSuccess);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to record domain performance for {Url}", request.Url);
            }

            // 解析阶段
            var parseResult = await this.ParseContentAsync(downloadResult, request);
            if (parseResult == null)
            {
                this.logger.LogWarning("Failed to parse {Url}", request.Url);
                this.metrics?.RecordUrlFailed(request.Url);
                await this.scheduler.FailAsync(request, "parse returned no result");
                return;
            }

            // 存储阶段
            var storageStartTime = Stopwatch.GetTimestamp();
            await this.StoreResultAsync(parseResult, request);
            var storageDurationMs = (double)(Stopwatch.GetTimestamp() - storageStartTime) * 1000 / Stopwatch.Frequency;

            // 记录成功处理的URL和各个阶段的指标
            if (this.metrics != null)
            {
                try
                {
                    var domain = new Uri(request.Url).Host;
                    var contentLength = downloadResult.Content?.Length ?? 0;
                    var statusCode = downloadResult.StatusCode;

                    this.metrics.RecordUrlProcessed(
                        domain,
                        statusCode,
                        contentLength,
                        downloadResult.DownloadTimeMs,
                        parseResult.ParseTimeMs,
                        storageDurationMs);

                    // 记录下载的字节数
                    this.metrics.RecordBytesDownloaded(contentLength);

                    // 记录HTTP状态码
                    this.metrics.RecordHttpStatusCode(statusCode, domain);
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record metrics for {Url}", request.Url);
                }
            }

            // 批量添加发现的链接
            if (parseResult.Links?.Count > 0 && crawlConfig != null && request.Depth < crawlConfig.MaxDepth)
            {
                var discoveredRequests = parseResult.Links.Select(url => new CrawlRequest
                {
                    Url = url,
                    Depth = request.Depth + 1,
                    Priority = request.Priority - 1, // 优先级递减
                    Configuration = request.Configuration,
                }).ToList();

                var addedCount = await this.scheduler.AddUrlsAsync(discoveredRequests);
                this.logger.LogDebug(
                    "Discovered {TotalUrls} URLs from {SourceUrl}, added {AddedUrls} to scheduler",
                    parseResult.Links.Count,
                    request.Url,
                    addedCount);

                // 触发URL发现事件
                this.OnUrlDiscovered?.Invoke(this, new UrlDiscoveredEventArgs
                {
                    SourceUrl = request.Url,
                    DiscoveredUrls = [.. parseResult.Links],
                    AddedUrls = addedCount,
                });
            }

            // 触发爬取完成事件
            await this.scheduler.CompleteAsync(request);
            this.OnCrawlCompleted?.Invoke(this, new CrawlCompletedEventArgs
            {
                Url = request.Url,
                Depth = request.Depth,
                ContentType = parseResult.ContentType,
                ContentLength = parseResult.Content?.Length ?? 0,
                DiscoveredUrls = parseResult.DiscoveredUrls?.Count ?? 0,
            });
        }
        catch (OperationCanceledException)
        {
            this.logger.LogDebug("Request processing canceled for {Url}", request.Url);
            this.metrics?.RecordUrlFailed(request.Url);
            await this.scheduler.FailAsync(request, "request canceled");
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error processing {Url}", request.Url);

            // 记录错误
            try
            {
                var domain = new Uri(request.Url).Host;
                this.metrics?.RecordError(domain, ex.GetType().Name, ex.Message);
            }
            catch (UriFormatException)
            {
                // 如果URL格式无效，使用"unknown"作为域名
                this.metrics?.RecordError("unknown", ex.GetType().Name, ex.Message);
            }

            this.metrics?.RecordUrlFailed(request.Url);

            // 交回调度器：未超过重试上限时自动回队，避免失败即永久丢失
            await this.scheduler.FailAsync(request, ex.Message);

            // 触发爬取错误事件
            this.OnCrawlError?.Invoke(this, new CrawlErrorEventArgs
            {
                Url = request.Url,
                Depth = request.Depth,
                ErrorMessage = ex.Message,
                Exception = ex,
            });
        }
    }

    /// <summary>
    /// 下载内容.
    /// </summary>
    /// <param name="request">要下载的爬取请求.</param>
    /// <returns>下载结果.</returns>
    /// <remarks>
    /// 下载指定URL的内容，包括检查robots.txt规则、防机器人检查和重试逻辑。.
    /// </remarks>
    private async Task<DownloadResult?> DownloadContentAsync(CrawlRequest request)
    {
        try
        {
            string? domain = null;
            try
            {
                domain = new Uri(request.Url).Host;
            }
            catch (UriFormatException)
            {
                domain = "invalid_url";
            }

            // 检查robots.txt规则
            if (this.robotsTxtParser != null && !await this.robotsTxtParser.IsAllowedAsync(request.Url))
            {
                var robotsEx = new RobotsTxtException(request.Url, $"URL {request.Url} is disallowed by robots.txt");
                this.logger.LogDebug("URL {Url} is disallowed by robots.txt", request.Url);

                // 使用错误处理服务处理robots.txt禁止访问的情况
                if (this.errorHandlingService != null)
                {
                    return this.errorHandlingService.HandleDownloadException(request.Url, robotsEx);
                }
                else
                {
                    // 回退处理
                    this.metrics?.RecordUrlFailed(domain, "robots_txt_disallowed");
                    return null;
                }
            }

            // 防机器人检查
            if (this.antiBotService != null && !this.antiBotService.ShouldProcess(request.Url))
            {
                this.logger.LogDebug("URL {Url} is skipped due to anti-bot rules", request.Url);
                this.metrics?.RecordUrlFailed(domain, "anti_bot_skipped");
                return null;
            }

            // 获取Downloader类型的插件，并按优先级排序（降序）
            var downloaderPlugins = this.GetPluginsByType(PluginType.Downloader)
                .Where(p => p.EntryPointType.IsAssignableTo(typeof(IDownloader)))
                .OrderByDescending(p => p.Priority)
                .ToList();

            DownloadResult? downloadResult = null;

            // 如果有下载器插件
            if (downloaderPlugins.Count != 0)
            {
                // 实现简单的链式调用：使用优先级最高的插件，如果失败则回退到下一个插件
                foreach (var plugin in downloaderPlugins)
                {
                    try
                    {
                        var pluginDownloader = await this.GetOrCreatePluginInstanceAsync<IDownloader>(plugin);
                        this.logger.LogInformation("Using plugin downloader '{Name}' (priority: {Priority}) for {Url}", plugin.PluginName, plugin.Priority, request.Url);
                        downloadResult = await pluginDownloader.DownloadAsync(request);

                        // 如果下载成功，跳出循环
                        if (downloadResult != null && !string.IsNullOrEmpty(downloadResult.Content))
                        {
                            break;
                        }

                        this.logger.LogWarning("Plugin downloader '{Name}' returned empty content for {Url}", plugin.PluginName, request.Url);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Plugin downloader '{Name}' failed for {Url}", plugin.PluginName, request.Url);

                        // 继续尝试下一个插件
                        continue;
                    }
                }

                // 如果所有插件都失败，使用默认下载器
                if (downloadResult == null || string.IsNullOrEmpty(downloadResult.Content))
                {
                    this.logger.LogInformation("All plugin downloaders failed, using default downloader for {Url}", request.Url);
                    downloadResult = await this.downloader.DownloadAsync(request);
                }
            }
            else
            {
                // 否则使用默认下载器
                downloadResult = await this.downloader.DownloadAsync(request);
            }

            // 记录下载结果指标
            if (downloadResult != null && this.metrics != null)
            {
                try
                {
                    var bytesDownloaded = downloadResult.Content?.Length ?? 0;
                    var statusCode = downloadResult.StatusCode;

                    // 记录下载字节数
                    this.metrics.RecordBytesDownloaded(bytesDownloaded, domain);

                    // 记录HTTP状态码
                    this.metrics.RecordHttpStatusCode(statusCode, domain);

                    // 记录下载持续时间
                    this.metrics.RecordDownloadDuration(domain, downloadResult.DownloadTimeMs);
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record download metrics for {Url}", request.Url);
                }
            }

            return downloadResult;
        }
        catch (Exception ex)
        {
            // 使用错误处理服务处理下载异常
            DownloadResult? downloadResult = null;
            if (this.errorHandlingService != null)
            {
                downloadResult = this.errorHandlingService.HandleDownloadException(request.Url, ex);
            }
            else
            {
                // 回退到传统日志记录
                this.logger.LogError(ex, "Download error for {Url}", request.Url);
            }

            // 记录下载失败指标
            try
            {
                string? host = null;
                try
                {
                    host = new Uri(request.Url).Host;
                }
                catch (UriFormatException)
                {
                    host = "invalid_url";
                }

                this.metrics?.RecordUrlFailed(host, "download_exception");
                this.metrics?.RecordError(host, ex.GetType().Name);

                // 重试逻辑
                if (!string.IsNullOrEmpty(host) && this.retryStrategy != null && await this.retryStrategy.ShouldRetryAsync(host, ex, request.RetryCount))
                {
                    request.RetryCount++;
                    await this.scheduler.AddUrlAsync(request);
                    this.logger.LogInformation("Retrying {Url} ({RetryCount})", request.Url, request.RetryCount);

                    // 记录重试尝试
                    this.metrics?.RecordRetryAttempt(host, ex.GetType().Name);
                }
            }
            catch (UriFormatException)
            { /* URL格式错误，不重试 */
            }

            return downloadResult;
        }
    }

    /// <summary>
    /// 解析内容.
    /// </summary>
    /// <param name="downloadResult">要解析的下载结果.</param>
    /// <param name="request">对应的爬取请求.</param>
    /// <returns>解析结果.</returns>
    /// <remarks>
    /// 解析下载的内容，提取出有用的信息。.
    /// </remarks>
    private async Task<ParseResult?> ParseContentAsync(DownloadResult downloadResult, CrawlRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            // 获取Parser类型的插件，并按优先级排序（降序）
            var parserPlugins = this.GetPluginsByType(PluginType.Parser)
                .Where(p => p.EntryPointType.IsAssignableTo(typeof(IParser)))
                .OrderByDescending(p => p.Priority)
                .ToList();

            ParseResult? parseResult = null;

            // 如果有解析器插件
            if (parserPlugins.Count != 0)
            {
                // 实现简单的链式调用：使用优先级最高的插件，如果失败则回退到下一个插件
                foreach (var plugin in parserPlugins)
                {
                    try
                    {
                        var pluginParser = await this.GetOrCreatePluginInstanceAsync<IParser>(plugin);
                        this.logger.LogInformation("Using plugin parser '{Name}' (priority: {Priority}) for {Url}", plugin.PluginName, plugin.Priority, downloadResult.Url);
                        parseResult = await pluginParser.ParseAsync(downloadResult);

                        // 如果解析成功，跳出循环
                        if (parseResult != null)
                        {
                            break;
                        }

                        this.logger.LogWarning("Plugin parser '{Name}' returned null result for {Url}", plugin.PluginName, downloadResult.Url);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Plugin parser '{Name}' failed for {Url}", plugin.PluginName, downloadResult.Url);

                        // 继续尝试下一个插件
                        continue;
                    }
                }

                // 如果所有插件都失败，使用默认解析器
                if (parseResult == null)
                {
                    this.logger.LogInformation("All plugin parsers failed, using default parser for {Url}", downloadResult.Url);
                    parseResult = await this.parser.ParseAsync(downloadResult);
                }
            }
            else
            {
                // 否则使用默认解析器
                parseResult = await this.parser.ParseAsync(downloadResult);
            }

            // 记录解析持续时间
            stopwatch.Stop();
            if (this.metrics != null)
            {
                try
                {
                    string? domain = null;
                    try
                    {
                        domain = new Uri(request.Url).Host;
                    }
                    catch (UriFormatException)
                    {
                        domain = "invalid_url";
                    }

                    this.metrics.RecordParseDuration(domain, stopwatch.Elapsed.TotalMilliseconds, downloadResult.ContentType ?? "html");
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record parse metrics for {Url}", request.Url);
                }
            }

            return parseResult;
        }
        catch (Exception ex)
        {
            // 记录解析失败指标
            stopwatch.Stop();

            // 使用错误处理服务处理解析异常
            ParseResult? parseResult = null;
            if (this.errorHandlingService != null)
            {
                parseResult = this.errorHandlingService.HandleParseException(request.Url, ex);
            }
            else
            {
                // 回退到传统日志记录
                this.logger.LogError(ex, "Parse error for {Url}", request.Url);
            }

            try
            {
                string? domain = null;
                try
                {
                    domain = new Uri(request.Url).Host;
                }
                catch (UriFormatException)
                {
                    domain = "invalid_url";
                }

                this.metrics?.RecordUrlFailed(domain, "parse_exception");
                this.metrics?.RecordError(domain, ex.GetType().Name);
                this.metrics?.RecordParseDuration(domain, stopwatch.Elapsed.TotalMilliseconds, "error");

                // 解析错误重试逻辑
                if (!string.IsNullOrEmpty(domain) && this.retryStrategy != null && await this.retryStrategy.ShouldRetryAsync(domain, ex, request.RetryCount))
                {
                    request.RetryCount++;
                    await this.scheduler.AddUrlAsync(request);
                    this.logger.LogInformation("Retrying parsing {Url} ({RetryCount})", request.Url, request.RetryCount);

                    // 记录重试尝试
                    this.metrics?.RecordRetryAttempt(domain, ex.GetType().Name);
                }
            }
            catch (Exception metricsEx)
            {
                this.logger.LogError(metricsEx, "Failed to record parse error metrics for {Url}", request.Url);
            }

            return parseResult;
        }
    }

    /// <summary>
    /// 存储结果.
    /// </summary>
    /// <param name="parseResult">要存储的解析结果.</param>
    /// <param name="request">对应的爬取请求.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 将解析结果和爬取请求存储到数据库中。.
    /// </remarks>
    private async Task StoreResultAsync(ParseResult parseResult, CrawlRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = new CrawlResult
            {
                Request = request,
                ParseResult = parseResult,
                ProcessedAt = DateTime.UtcNow,
            };

            // 获取Storage类型的插件，并按优先级排序（降序）
            var storagePlugins = this.GetPluginsByType(PluginType.Storage)
                .Where(p => p.EntryPointType.IsAssignableTo(typeof(IStorageProvider)))
                .OrderByDescending(p => p.Priority)
                .ToList();

            bool storageSuccess = false;

            // 如果有存储插件
            if (storagePlugins.Count != 0)
            {
                // 实现简单的链式调用：使用优先级最高的插件，如果失败则回退到下一个插件
                foreach (var plugin in storagePlugins)
                {
                    try
                    {
                        var pluginStorage = await this.GetOrCreatePluginInstanceAsync<IStorageProvider>(plugin);
                        this.logger.LogInformation("Using plugin storage '{Name}' (priority: {Priority}) for {Url}", plugin.PluginName, plugin.Priority, request.Url);
                        await pluginStorage.SaveAsync(result);
                        storageSuccess = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Plugin storage '{Name}' failed for {Url}", plugin.PluginName, request.Url);

                        // 继续尝试下一个插件
                        continue;
                    }
                }

                // 如果所有插件都失败，使用默认存储提供器
                if (!storageSuccess)
                {
                    this.logger.LogInformation("All plugin storages failed, using default storage for {Url}", request.Url);
                    await this.storage.SaveAsync(result);
                }
            }
            else
            {
                // 否则使用默认存储提供器
                await this.storage.SaveAsync(result);
            }

            // 记录存储持续时间
            stopwatch.Stop();
            if (this.metrics != null)
            {
                try
                {
                    string? domain = null;
                    try
                    {
                        domain = new Uri(request.Url).Host;
                    }
                    catch (UriFormatException)
                    {
                        domain = "invalid_url";
                    }

                    this.metrics.RecordStorageDuration(domain, stopwatch.Elapsed.TotalMilliseconds, "database");
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record storage metrics for {Url}", request.Url);
                }
            }
        }
        catch (Exception ex)
        {
            // 记录存储失败指标
            stopwatch.Stop();
            this.logger.LogError(ex, "Storage error for {Url}", request.Url);
            try
            {
                string? domain = null;
                try
                {
                    domain = new Uri(request.Url).Host;
                }
                catch (UriFormatException)
                {
                    domain = "invalid_url";
                }

                this.metrics?.RecordUrlFailed(domain, "storage_exception");
                this.metrics?.RecordError(domain, ex.GetType().Name);
                this.metrics?.RecordStorageDuration(domain, stopwatch.Elapsed.TotalMilliseconds, "error");
            }
            catch (Exception metricsEx)
            {
                this.logger.LogError(metricsEx, "Failed to record storage error metrics for {Url}", request.Url);
            }

            throw; // 存储错误应该被上层捕获并处理
        }
    }

    /// <summary>
    /// 初始化组件.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 初始化所有必要的组件，包括调度器、下载器、解析器、存储和其他服务。.
    /// </remarks>
    private async Task InitializeComponentsAsync()
    {
        try
        {
            // 初始化各个组件
            await this.scheduler.InitializeAsync();
            await this.downloader.InitializeAsync();
            await this.parser.InitializeAsync();
            await this.storage.InitializeAsync();

            // 元数据存储若不是同一个实例（外部自行注入），也必须初始化，否则连接未打开就写状态
            if (this.metadataStore != null && !ReferenceEquals(this.metadataStore, this.storage))
            {
                await ((this.metadataStore as ICrawlerComponent)?.InitializeAsync() ?? Task.CompletedTask);
            }

            // 初始化其他组件
            if (this.robotsTxtParser != null)
            {
                await this.robotsTxtParser.InitializeAsync();
            }

            if (this.antiBotService != null)
            {
                await this.antiBotService.InitializeAsync();
            }

            if (this.retryStrategy != null)
            {
                await ((this.retryStrategy as ICrawlerComponent)?.InitializeAsync() ?? Task.CompletedTask);
            }

            // 加载插件
            if (this.pluginLoader != null)
            {
                // 使用配置中的插件目录，如果没有配置则使用默认目录
                string pluginsDirectory = this.currentConfig?.PluginsDirectory ?? Path.Combine(AppContext.BaseDirectory, "Plugins");
                var loadedPlugins = await this.pluginLoader.LoadPluginsAsync(pluginsDirectory);
                this.logger.LogInformation("Loaded {PluginCount} plugins from directory: {PluginsDirectory}", loadedPlugins.Count(), pluginsDirectory);

                // 将插件按类型分类存储
                foreach (var plugin in loadedPlugins)
                {
                    if (!this.pluginsByType.TryGetValue(plugin.PluginType, out List<IPlugin>? value))
                    {
                        value = [];
                        this.pluginsByType[plugin.PluginType] = value;
                    }

                    value.Add(plugin);
                    this.logger.LogInformation("Added plugin '{Name}' (v{Version}) of type {Type}", plugin.PluginName, plugin.Version, plugin.PluginType);

                    // 预创建插件实例并初始化，确保生命周期管理完整
                    try
                    {
                        var instance = (ICrawlerComponent)Activator.CreateInstance(plugin.EntryPointType) !;
                        await instance.InitializeAsync();
                        this.pluginInstanceCache[plugin.EntryPointType] = instance;
                        this.logger.LogInformation("Initialized plugin instance for '{Name}'", plugin.PluginName);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Failed to initialize plugin instance for '{Name}'", plugin.PluginName);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error initializing components");
            throw;
        }
    }

    /// <summary>
    /// 关闭组件.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 关闭所有初始化的组件，释放资源。.
    /// </remarks>
    private async Task ShutdownComponentsAsync()
    {
        try
        {
            // 卸载插件
            if (this.pluginLoader != null)
            {
                await this.pluginLoader.UnloadAllPluginsAsync();
                this.logger.LogInformation("Unloaded all plugins");
            }

            // 关闭并清理缓存中的插件实例
            foreach (var instance in this.pluginInstanceCache.Values)
            {
                try
                {
                    await instance.ShutdownAsync();
                    this.logger.LogInformation("Shutdown cached plugin instance of type {Type}", instance.GetType().FullName);
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to shutdown cached plugin instance of type {Type}", instance.GetType().FullName);
                }
            }

            this.pluginInstanceCache.Clear();

            // 关闭各个组件 - 按相反顺序关闭
            if (this.retryStrategy != null)
            {
                await ((this.retryStrategy as ICrawlerComponent)?.ShutdownAsync() ?? Task.CompletedTask);
            }

            if (this.antiBotService != null)
            {
                await this.antiBotService.ShutdownAsync();
            }

            if (this.robotsTxtParser != null)
            {
                await this.robotsTxtParser.ShutdownAsync();
            }

            await this.storage.ShutdownAsync();
            await this.parser.ShutdownAsync();
            await this.downloader.ShutdownAsync();
            await this.scheduler.ShutdownAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error shutting down components");
        }
    }

    /// <summary>
    /// 保存初始爬取状态.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 保存当前爬取的初始状态，包括作业ID、开始时间和当前状态。.
    /// </remarks>
    private async Task SaveInitialCrawlStateAsync()
    {
        try
        {
            if (this.metadataStore != null)
            {
                var state = new CrawlState
                {
                    JobId = this.currentJobId ?? string.Empty,
                    StartTime = this.startTime,
                    Status = this.CurrentStatus,
                };
                await this.metadataStore.SaveCrawlStateAsync(state);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error saving initial crawl state");
        }
    }

    /// <summary>
    /// 监控并调整线程池大小.
    /// </summary>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>任务完成时的任务.</returns>
    private async Task MonitorAndAdjustThreadPoolAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && this.isRunning)
            {
                await Task.Delay(this.threadAdjustIntervalMs, cancellationToken);

                // 获取当前队列长度和工作线程数
                int queueLength = this.scheduler.QueuedCount;

                // 用存活线程数而不是任务列表长度：已退出的任务仍留在列表里，会把并发数算高
                int currentWorkerCount = Volatile.Read(ref this.liveWorkerCount);

                // 保存当前队列长度到历史记录
                this.queueLengthHistory.Add(queueLength);
                if (this.queueLengthHistory.Count > MaxHistoryPoints)
                {
                    this.queueLengthHistory.TryTake(out _);
                }

                // 调用自适应阈值管理器，根据历史数据动态调整队列阈值
                this.AdaptiveThresholdManager();

                // 动态调整线程数
                if (queueLength > this.queueThresholdHigh && currentWorkerCount < this.maxWorkerCount)
                {
                    // 队列堆积，智能增加线程数
                    int newWorkersToAdd = Math.Min(this.maxWorkerCount - currentWorkerCount, Math.Max(1, queueLength / 10));
                    this.AddWorkerThreads(newWorkersToAdd);
                    this.logger.LogInformation(
                        "Increased worker count to {NewCount} due to high queue length ({QueueLength})",
                        currentWorkerCount + newWorkersToAdd,
                        queueLength);
                }
                else if (queueLength < this.queueThresholdLow && currentWorkerCount > this.minWorkerCount)
                {
                    // 队列较空，减少线程数
                    int workersToRemove = Math.Min(2, currentWorkerCount - this.minWorkerCount);
                    this.RemoveWorkerThreads(workersToRemove);
                    this.logger.LogInformation(
                        "Decreased worker count to {NewCount} due to low queue length ({QueueLength})",
                        currentWorkerCount - workersToRemove,
                        queueLength);
                }

                // 自动停止逻辑
                if (this.enableAutoStop)
                {
                    if (queueLength == 0)
                    {
                        // 任务队列为空，记录起始时间
                        if (this.queueEmptyStartTime == null)
                        {
                            this.queueEmptyStartTime = DateTime.UtcNow;
                            this.logger.LogInformation("Task queue became empty. Auto-stop timer started.");
                        }
                        else
                        {
                            // 检查是否超过超时时间
                            if (DateTime.UtcNow - this.queueEmptyStartTime >= this.autoStopTimeout)
                            {
                                this.logger.LogInformation(
                                    "Auto-stop timeout reached. Queue has been empty for {Duration}. Stopping crawler.",
                                    DateTime.UtcNow - this.queueEmptyStartTime);
                                await this.StopAsync();
                                break;
                            }
                            else
                            {
                                this.logger.LogDebug(
                                    "Queue remains empty. Auto-stop timer: {Elapsed} / {Timeout}",
                                    DateTime.UtcNow - this.queueEmptyStartTime,
                                    this.autoStopTimeout);
                            }
                        }
                    }
                    else
                    {
                        // 任务队列不为空，重置计时器
                        if (this.queueEmptyStartTime != null)
                        {
                            this.queueEmptyStartTime = null;
                            this.logger.LogInformation("Task queue is no longer empty. Auto-stop timer reset.");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            this.logger.LogInformation("Thread pool monitoring task was canceled");
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error in thread pool monitoring task");
        }
    }

    /// <summary>
    /// 添加工作线程.
    /// </summary>
    /// <param name="count">要添加的线程数.</param>
    private void AddWorkerThreads(int count)
    {
        if (this.cancellationTokenSource?.IsCancellationRequested == true || count <= 0)
        {
            return;
        }

        lock (this.workerTasksLock)
        {
            // 清掉已结束的任务，避免列表只增不减
            this.workerTasks.RemoveAll(task => task.IsCompleted);

            // 抬高目标数，否则新线程进队列后会被空闲判定立刻劝退
            int newTarget = Math.Min(this.maxWorkerCount, Volatile.Read(ref this.liveWorkerCount) + count);
            Volatile.Write(ref this.targetWorkerCount, newTarget);

            for (int i = 0; i < count; i++)
            {
                int workerId = Interlocked.Increment(ref this.nextWorkerId);
                this.workerTasks.Add(this.WorkerLoopAsync(workerId, this.cancellationTokenSource!.Token));
            }
        }
    }

    /// <summary>
    /// 移除工作线程.
    /// </summary>
    /// <param name="count">要移除的线程数.</param>
    private void RemoveWorkerThreads(int count)
    {
        if (count <= 0)
        {
            return;
        }

        // 只下调目标数：空闲线程在下一轮取不到任务时自行退出，避免直接从外部中断线程
        int live = Volatile.Read(ref this.liveWorkerCount);
        int newTarget = Math.Max(this.minWorkerCount, live - count);
        Volatile.Write(ref this.targetWorkerCount, newTarget);

        this.logger.LogInformation(
            "Lowered target worker count to {Target} (live: {Live})",
            newTarget,
            live);
    }

    /// <summary>
    /// 保存最终爬取状态.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 保存当前爬取的最终状态，包括作业ID、开始时间、结束时间和当前状态。.
    /// </remarks>
    private async Task SaveFinalCrawlStateAsync()
    {
        try
        {
            if (this.metadataStore != null)
            {
                var state = new CrawlState
                {
                    JobId = this.currentJobId ?? string.Empty,
                    StartTime = this.startTime,
                    EndTime = DateTime.UtcNow,
                    Status = this.CurrentStatus,
                };
                await this.metadataStore.SaveCrawlStateAsync(state);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error saving final crawl state");
        }
    }
}