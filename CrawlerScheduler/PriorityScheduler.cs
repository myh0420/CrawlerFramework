// CrawlerScheduler/PriorityScheduler.cs
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerEntity.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;

namespace CrawlerFramework.CrawlerScheduler;
/// <summary>
/// 优先级调度器，负责管理爬取请求的队列和优先级，并支持域名请求节流
/// </summary>
/// <remarks>
/// <para>PriorityScheduler是爬虫框架的任务调度核心组件，负责：</para>
/// <list type="bullet">
/// <item>根据URL优先级、深度、域名性能等因素动态计算请求优先级</item>
/// <item>管理爬取请求队列，确保高优先级请求优先处理</item>
/// <item>支持域名请求节流，避免对目标网站造成过大压力</item>
/// <item>记录和分析域名性能数据，用于动态调整优先级</item>
/// <item>处理URL标准化和去重</item>
/// </list>
/// </remarks>
/// <example>
/// <code>
/// var scheduler = new PriorityScheduler(urlFilter, delayManager, logger);
/// var added = await scheduler.AddUrlAsync(new CrawlRequest { Url = "https://example.com", Priority = 10, Depth = 0 });
/// </code>
/// </example>
public class PriorityScheduler : IScheduler
{
    /// <summary>
    /// 优先级队列
    /// </summary>
    private readonly PriorityQueue<CrawlRequest, int> _priorityQueue = new();
    /// <summary>
    /// 队列锁
    /// </summary>
    private readonly ReaderWriterLockSlim _queueLock = new();
    /// <summary>
    /// 已处理URL字典，值表示该URL当前所处状态
    /// </summary>
    private readonly ConcurrentDictionary<string, UrlState> _urlStates = new();
    /// <summary>
    /// 完成顺序，用于在追踪表超限时淘汰最早的已完成记录
    /// </summary>
    private readonly ConcurrentQueue<string> _completionOrder = new();
    /// <summary>
    /// 因域名节流需要延后处理的请求，键为可处理的绝对时间（Ticks）
    /// </summary>
    private readonly PriorityQueue<CrawlRequest, long> _delayedQueue = new();
    /// <summary>
    /// 成功处理完成的URL数量
    /// </summary>
    private int _processedCount;
    /// <summary>
    /// 追踪表最大条目数，超出后淘汰最早的已完成记录，避免长跑内存持续增长
    /// </summary>
    private int _maxTrackedUrls = 200_000;
    /// <summary>
    /// 域名仍在冷却期时，默认延后多少秒重投
    /// </summary>
    private const int DelayedRequeueSeconds = 2;

    /// <summary>
    /// 单次出队最多扫描的队列条数，避免域名冷却期整队列空转.
    /// </summary>
    private const int MaxScanPerDequeue = 32;
    /// <summary>
    /// 域名并发许可已满时，默认延后多少毫秒重投
    /// </summary>
    private const int DomainGateRequeueMilliseconds = 200;
    /// <summary>
    /// 已占用的域名并发许可：许可键 → 域名
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _domainPermits = new(StringComparer.Ordinal);
    /// <summary>
    /// URL过滤规则
    /// </summary>
    private readonly IUrlFilter _urlFilter;
    /// <summary>
    /// 域名延迟管理器
    /// </summary>
    private readonly IDomainDelayManager _delayManager;
    /// <summary>
    /// 日志记录器
    /// </summary>
    private readonly ILogger<PriorityScheduler> _logger;

    /// <summary>
    /// 本轮最多接受的 URL 数（0 表示不限制）
    /// </summary>
    private int _maxAcceptedUrls;

    /// <summary>
    /// 本轮已接受的 URL 数，用于页数预算
    /// </summary>
    private int _acceptedUrlCount;

    /// <summary>
    /// 本轮每个 URL 的调度重投预算；null 表示没表态，沿用请求对象上的默认值（3）
    /// </summary>
    private int? _runMaxRetries;

    /// <summary>
    /// 每完成多少个 URL 落一次状态快照
    /// </summary>
    private const int SnapshotEveryNCompletions = 200;

    /// <summary>
    /// URL 状态快照存储，仅在设置 <see cref="StateFilePath"/> 后启用
    /// </summary>
    private UrlStateSnapshotStore? _snapshotStore;

    /// <summary>
    /// 快照写入闸门，避免周期落盘与关闭落盘并发写同一个文件
    /// </summary>
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);

    /// <summary>
    /// 距离上次快照完成的 URL 数量
    /// </summary>
    private int _completedSinceSnapshot;

    /// <summary>
    /// Gets or sets 状态快照文件路径；设置后重启时可跳过已处理 URL，为 null 表示不落盘
    /// </summary>
    /// <remarks>
    /// 不需要新增构造参数，容器注册与手工 new 都不受影响。
    /// </remarks>
    public string? StateFilePath { get; set; }

    /// <summary>
    /// 初始化 <see cref="PriorityScheduler"/> 类的新实例.
    /// </summary>
    /// <param name="urlFilter">URL过滤器，用于判断是否允许处理特定URL</param>
    /// <param name="delayManager">域名延迟管理器，用于控制对同一域名的请求频率</param>
    /// <param name="logger">日志记录器，用于记录运行时信息和错误</param>
    /// <exception cref="ArgumentNullException">当urlFilter或delayManager参数为null时抛出.</exception>
    public PriorityScheduler(IUrlFilter urlFilter, IDomainDelayManager delayManager,
        ILogger<PriorityScheduler> logger)
    {
        _urlFilter = urlFilter ?? throw new ArgumentNullException(nameof(urlFilter), "URL过滤器不能为空");
        _delayManager = delayManager ?? throw new ArgumentNullException(nameof(delayManager), "域名延迟管理器不能为空");
        _logger = logger ?? throw new ArgumentNullException(nameof(logger), "日志记录器不能为空");
    }

    /// <summary>
    /// 任务ID生成器
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _taskCounter = new();
    /// <summary>
    /// 队列中待处理URL数量
    /// </summary>
    public int QueuedCount
    {
        get
        {
            _queueLock.EnterReadLock();
            try
            {
                return _priorityQueue.Count + _delayedQueue.Count;
            }
            finally
            {
                _queueLock.ExitReadLock();
            }
        }
    }
    /// <summary>
    /// 已处理URL数量（仅统计成功完成的数量）
    /// </summary>
    public int ProcessedCount => Volatile.Read(ref _processedCount);
    /// <summary>
    /// URL 在调度器中的生命周期状态
    /// </summary>
    private enum UrlState
    {
        /// <summary>
        /// 已入队待处理
        /// </summary>
        Queued,
        /// <summary>
        /// 已被 worker 取出处理中
        /// </summary>
        Running,
        /// <summary>
        /// 处理成功，不再重复抓取
        /// </summary>
        Done,
        /// <summary>
        /// 处理失败且超过重试上限，进入死信状态
        /// </summary>
        Failed,
    }
    /// <summary>
    /// 处理过程中的错误数量
    /// </summary>
    public int ErrorCount => Volatile.Read(ref _errorCount);
    /// <summary>
    /// 错误计数（原子递增）
    /// </summary>
    private int _errorCount;
    /// <summary>
    /// 任务ID前缀
    /// </summary>
    private static string TaskIdPrefix => $"task_{Environment.MachineName}_";

    /// <summary>
    /// 域名性能数据
    /// </summary>
    private class DomainPerformanceData
    {
        public int SuccessCount { get; set; } = 0;
        public int ErrorCount { get; set; } = 0;
        public long TotalDownloadTimeMs { get; set; } = 0;
        public long LastDownloadTimeMs { get; set; } = 0;
        public DateTime LastSuccessTime { get; set; } = DateTime.MinValue;
        public DateTime LastErrorTime { get; set; } = DateTime.MinValue;
        public int TotalRequests { get; set; } = 0;
        public long TotalBytesDownloaded { get; set; } = 0;

        public double AverageDownloadTimeMs => SuccessCount > 0 ? (double)TotalDownloadTimeMs / SuccessCount : 0;
        public double ErrorRate => (SuccessCount + ErrorCount) > 0 ? (double)ErrorCount / (SuccessCount + ErrorCount) : 0;
    }

    /// <summary>
    /// 域名性能数据字典
    /// </summary>
    private readonly ConcurrentDictionary<string, DomainPerformanceData> _domainPerformanceData = [];

    /// <summary>
    /// 记录域名的下载性能数据
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="downloadTimeMs">下载时间（毫秒）</param>
    /// <param name="isSuccess">是否下载成功</param>
    public void RecordDomainPerformance(string domain, long downloadTimeMs, bool isSuccess)
    {
        var performanceData = _domainPerformanceData.GetOrAdd(domain, _ => new DomainPerformanceData());

        lock (performanceData)
        {
            performanceData.TotalRequests++;
            
            if (isSuccess)
            {
                performanceData.SuccessCount++;
                performanceData.TotalDownloadTimeMs += downloadTimeMs;
                performanceData.LastDownloadTimeMs = downloadTimeMs;
                performanceData.LastSuccessTime = DateTime.UtcNow;
            }
            else
            {
                performanceData.ErrorCount++;
                Interlocked.Increment(ref _errorCount);
                performanceData.LastErrorTime = DateTime.UtcNow;
            }
        }
    }
    /// <summary>
    /// 初始化组件
    /// </summary>
    public async Task InitializeAsync()
    {
        if (!string.IsNullOrWhiteSpace(this.StateFilePath))
        {
            _snapshotStore = new UrlStateSnapshotStore(this.StateFilePath);
            var entries = await _snapshotStore.LoadAsync();

            int restoredDone = 0;
            int restoredFailed = 0;

            foreach (var entry in entries)
            {
                if (string.IsNullOrEmpty(entry.Url) || !Enum.IsDefined(typeof(UrlState), entry.State))
                {
                    continue;
                }

                var state = (UrlState)entry.State;
                if (state != UrlState.Done && state != UrlState.Failed)
                {
                    // 排队中与执行中的条目重启后没有意义，交给种子或链接发现重新入队
                    continue;
                }

                if (!_urlStates.TryAdd(entry.Url, state))
                {
                    continue;
                }

                if (state == UrlState.Done)
                {
                    _completionOrder.Enqueue(entry.Url);
                    restoredDone++;
                }
                else
                {
                    restoredFailed++;
                }
            }

            Interlocked.Add(ref _processedCount, restoredDone);
            Interlocked.Add(ref _errorCount, restoredFailed);

            _logger.LogInformation(
                "Restored URL state from {Path}: {Done} completed, {Failed} failed",
                this.StateFilePath,
                restoredDone,
                restoredFailed);
        }

        _logger.LogInformation("PriorityScheduler initialized with distributed support");
    }

    /// <summary>
    /// 添加URL到队列
    /// </summary>
    /// <param name="request">要添加的爬取请求</param>
    /// <returns>如果URL被添加到队列则返回true，否则返回false</returns>
    public async Task<bool> AddUrlAsync(CrawlRequest request)
    {
        try
        {
            // URL标准化
            var normalizedUrl = NormalizeUrl(request.Url);
            request.Url = normalizedUrl;

            // 检查URL过滤规则
            if (!_urlFilter.IsAllowed(normalizedUrl))
            {
                return false;
            }

            // 域名仍在冷却期时不再丢弃，改为延后重投
            var domain = new Uri(normalizedUrl).Host;
            string requestType = GetRequestType(request);
            var canProcessNow = await _delayManager.CanProcessAsync(domain, requestType);

            // 生成唯一任务ID
            request.TaskId = GenerateTaskId(domain);
            request.QueuedAt = DateTime.UtcNow;

            var accepted = this.EnqueueCore(request, normalizedUrl, canProcessNow, delay: canProcessNow ? null : this.GetDomainCooldown(domain, requestType));
            if (!accepted)
            {
                return false;
            }

            if (canProcessNow)
            {
                _logger.LogDebug(
                    "URL added to queue: {Url} with priority {Priority}, task ID: {TaskId}",
                    normalizedUrl,
                    CalculatePriority(request),
                    request.TaskId);
            }
            else
            {
                _logger.LogDebug(
                    "Domain {Domain} is cooling down, URL delayed {Ms}ms: {Url}, task ID: {TaskId}",
                    domain,
                    (int)Math.Ceiling(this.GetDomainCooldown(domain, requestType).TotalMilliseconds),
                    normalizedUrl,
                    request.TaskId);
            }

            return true;
        }
        catch (UriFormatException ex)
        {
            _logger.LogWarning(ex, "Invalid URL format: {Url}", request.Url);
            return false;
        }
    }

    /// <summary>
    /// 在同一个写锁区间内完成"状态检查 + 入队 + 状态标记"，避免并发重复入队
    /// </summary>
    /// <param name="request">待入队的请求</param>
    /// <param name="normalizedUrl">标准化后的URL</param>
    /// <param name="immediate">true 立即入队；false 进入延后队列</param>
    /// <param name="isRetry">是否由重试流程重新入队（重试不受去重校验限制）</param>
    /// <param name="delay">延后多久再投；为空时用 <see cref="DelayedRequeueSeconds"/> 兜底</param>
    /// <returns>是否被接受入队</returns>
    private bool EnqueueCore(CrawlRequest request, string normalizedUrl, bool immediate, bool isRetry = false, TimeSpan? delay = null)
    {
        this.ApplyRetryBudget(request);

        var priority = CalculatePriority(request);

        _queueLock.EnterWriteLock();
        try
        {
            if (!isRetry && _urlStates.TryGetValue(normalizedUrl, out _))
            {
                // 已在队列中、处理中、已完成或已进入死信的 URL 都不再重复入队
                return false;
            }

            // 页数预算：按"被接受进队列的 URL 数"算，重试重投不计入。
            // 放在去重判断之后，重复 URL 不会白白吃掉预算。
            if (!isRetry && Volatile.Read(ref _maxAcceptedUrls) > 0
                && Volatile.Read(ref _acceptedUrlCount) >= _maxAcceptedUrls)
            {
                _logger.LogWarning(
                    "已达到本轮页数上限 {Max}，不再接受新 URL：{Url}",
                    _maxAcceptedUrls,
                    normalizedUrl);
                return false;
            }

            if (immediate)
            {
                _priorityQueue.Enqueue(request, priority);
            }
            else
            {
                var wait = delay.HasValue && delay.Value > TimeSpan.Zero
                    ? delay.Value
                    : TimeSpan.FromSeconds(DelayedRequeueSeconds);

                var readyAt = DateTime.UtcNow.Add(wait);
                _delayedQueue.Enqueue(request, readyAt.Ticks);
            }

            _urlStates[normalizedUrl] = UrlState.Queued;
            Interlocked.Increment(ref _acceptedUrlCount);
            return true;
        }
        finally
        {
            _queueLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// 取域名剩余冷却时间，取不到时退回固定的延后秒数
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="requestType">请求类型</param>
    /// <returns>需要等待的时间</returns>
    private TimeSpan GetDomainCooldown(string domain, string requestType)
    {
        var remaining = _delayManager.GetRemainingDelay(domain, requestType);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(DelayedRequeueSeconds);
    }

    /// <summary>
    /// 批量添加URL到队列
    /// </summary>
    /// <param name="requests">要添加的爬取请求集合</param>
    /// <returns>成功添加到队列的URL数量</returns>
    public async Task<int> AddUrlsAsync(IEnumerable<CrawlRequest> requests)
    {
        int addedCount = 0;
        ConcurrentDictionary<string, bool> processedDomains = new();

        foreach (var request in requests)
        {
            try
            {
                // URL标准化
                var normalizedUrl = NormalizeUrl(request.Url);
                request.Url = normalizedUrl;

                // 检查URL过滤规则
                if (!_urlFilter.IsAllowed(normalizedUrl))
                {
                    continue;
                }

                var domain = new Uri(normalizedUrl).Host;
                string requestType = GetRequestType(request);

                // 批量场景下同一域名只问一次延迟管理器
                if (!processedDomains.TryGetValue(domain, out bool canProcessDomain))
                {
                    canProcessDomain = await _delayManager.CanProcessAsync(domain, requestType);
                    processedDomains[domain] = canProcessDomain;
                }

                // 生成唯一任务ID
                request.TaskId = GenerateTaskId(domain);
                request.QueuedAt = DateTime.UtcNow;

                // 冷却中的域名不再丢弃，进入延后队列
                if (this.EnqueueCore(
                    request,
                    normalizedUrl,
                    canProcessDomain,
                    delay: canProcessDomain ? null : this.GetDomainCooldown(domain, requestType)))
                {
                    addedCount++;
                }
            }
            catch (UriFormatException ex)
            {
                _logger.LogWarning(ex, "Invalid URL format: {Url}", request.Url);
            }
        }

        return addedCount;
    }

    /// <summary>
    /// 从队列中获取下一个待处理URL
    /// </summary>
    /// <returns>下一个待处理的爬取请求，如果队列为空则返回null</returns>
    public async Task<CrawlRequest?> GetNextAsync()
    {
        // 一次调用最多扫过“进入本次调用时的队列长度”这么多条：
        // 所有 URL 的域名都在冷却期或都顶到并发上限时，全被挡下就返回 null 让工作线程退避，
        // 否则这里会变成死循环空转 CPU。
        var scanBudget = 0;

        while (true)
        {
            CrawlRequest? request = null;

            _queueLock.EnterWriteLock();
            try
            {
                // 先把已经到点的延后请求放回主队列
                this.PromoteReadyDelayedRequests();

                if (scanBudget == 0)
                {
                    // 单次调用最多扫 32 条：整批 URL 都在同一域名冷却期时，
                    // 按队列长度扫描会让每次空转都把全队列翻一遍，白烧 CPU。
                    scanBudget = Math.Clamp(_priorityQueue.Count, 1, MaxScanPerDequeue);
                }

                if (_priorityQueue.Count == 0 || scanBudget-- <= 0)
                {
                    return null;
                }

                if (_priorityQueue.TryDequeue(out var req, out _))
                {
                    request = req;
                }
            }
            finally
            {
                _queueLock.ExitWriteLock();
            }

            if (request == null)
            {
                continue;
            }

            string domain;

            try
            {
                domain = new Uri(request.Url).Host;
            }
            catch (UriFormatException ex)
            {
                _logger.LogError(ex, "Invalid URL format when processing: {Url}", request.Url);
                _urlStates[request.Url] = UrlState.Failed;
                Interlocked.Increment(ref _errorCount);
                // 跳过无效URL，继续处理下一个
                continue;
            }

            var requestType = GetRequestType(request);

            // 先拿每域名并发许可，再判域名冷却：
            // 反过来先判冷却就会在并发已满时白占一次名额，把实际速率压到配置值以下。
            if (!await _delayManager.TryAcquireConcurrencyPermitAsync(domain))
            {
                this.RequeueAfterDomainGate(request, TimeSpan.FromMilliseconds(DomainGateRequeueMilliseconds));

                // 并发已满时继续扫描只会把整批 URL 反复取出再塞回去，直接让工作线程退避
                return null;
            }

            // 真正的限速必须发生在出队后、发请求前，否则同一域名的多个 URL 会在入队时
            // 同时判定“可以”，随后被多个工作线程并发打出去。
            // 优先用原子门控：查冷却与记录访问在同一把锁里完成，多线程不会同时放行。
            if (_delayManager is IAtomicDomainGate atomicGate)
            {
                var decision = atomicGate.TryReserveSlot(domain, requestType);
                if (!decision.Granted)
                {
                    _delayManager.ReleaseConcurrencyPermit(domain);
                    this.RequeueAfterDomainGate(request, decision.Remaining);
                    _logger.LogDebug(
                        "Domain {Domain} still cooling down, URL delayed another {Ms}ms: {Url}",
                        domain,
                        (int)Math.Ceiling(decision.Remaining.TotalMilliseconds),
                        request.Url);

                    // 同域名其余 URL 仍会在冷却期，继续扫只会空转，交回工作线程退避
                    return null;
                }
            }
            else if (!await _delayManager.CanProcessAsync(domain, requestType))
            {
                var remaining = _delayManager.GetRemainingDelay(domain, requestType);
                _delayManager.ReleaseConcurrencyPermit(domain);
                this.RequeueAfterDomainGate(request, remaining);
                _logger.LogDebug(
                    "Domain {Domain} still cooling down, URL delayed another {Ms}ms: {Url}",
                    domain,
                    (int)Math.Ceiling(remaining.TotalMilliseconds),
                    request.Url);
                return null;
            }
            else
            {
                await _delayManager.RecordAccessAsync(domain, requestType);
            }

            _domainPermits[PermitKey(request)] = domain;

            request.StartedAt = DateTime.UtcNow;
            _urlStates[request.Url] = UrlState.Running;
            return request;
        }
    }

    /// <summary>
    /// 把被域名门控挡下的请求按剩余冷却时间投回延后队列
    /// </summary>
    /// <param name="request">被挡下的请求</param>
    /// <param name="delay">需要等待的时间</param>
    private void RequeueAfterDomainGate(CrawlRequest request, TimeSpan delay)
    {
        var wait = delay < TimeSpan.FromMilliseconds(20) ? TimeSpan.FromMilliseconds(20) : delay;
        if (wait > TimeSpan.FromSeconds(10))
        {
            wait = TimeSpan.FromSeconds(10);
        }

        _queueLock.EnterWriteLock();
        try
        {
            // 期间可能已被别处标记为终态，不再回队
            if (_urlStates.TryGetValue(request.Url, out var state) &&
                (state == UrlState.Done || state == UrlState.Failed))
            {
                return;
            }

            _delayedQueue.Enqueue(request, DateTime.UtcNow.Add(wait).Ticks);
            _urlStates[request.Url] = UrlState.Queued;
        }
        finally
        {
            _queueLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// 释放请求占用的域名并发许可
    /// </summary>
    /// <param name="request">已结束的请求</param>
    private void ReleaseDomainPermit(CrawlRequest request)
    {
        if (_domainPermits.TryRemove(PermitKey(request), out var domain))
        {
            _delayManager.ReleaseConcurrencyPermit(domain);
        }
    }

    /// <summary>
    /// 并发许可的键：优先任务ID，缺失时退回请求ID
    /// </summary>
    /// <param name="request">爬取请求</param>
    /// <returns>许可键</returns>
    private static string PermitKey(CrawlRequest request)
    {
        return string.IsNullOrEmpty(request.TaskId) ? request.RequestId : request.TaskId;
    }

    /// <summary>
    /// 将已到可处理时间的延后请求移回主优先级队列（调用方需持有写锁）
    /// </summary>
    private void PromoteReadyDelayedRequests()
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        while (_delayedQueue.TryPeek(out var delayedRequest, out var readyAtTicks) && readyAtTicks <= nowTicks)
        {
            _delayedQueue.Dequeue();
            _priorityQueue.Enqueue(delayedRequest, CalculatePriority(delayedRequest));
        }
    }

    /// <summary>
    /// 标记请求处理成功
    /// </summary>
    /// <param name="request">已完成的请求</param>
    public Task CompleteAsync(CrawlRequest request)
    {
        if (request == null || string.IsNullOrEmpty(request.Url))
        {
            return Task.CompletedTask;
        }

        this.ReleaseDomainPermit(request);
        _urlStates[request.Url] = UrlState.Done;
        Interlocked.Increment(ref _processedCount);
        _completionOrder.Enqueue(request.Url);

        // 追踪表超限时淘汰最早的已完成记录，避免长跑内存无上限增长
        if (_urlStates.Count > _maxTrackedUrls)
        {
            this.TrimTrackedUrls();
        }

        return this.MaybeSaveSnapshotAsync();
    }

    /// <summary>
    /// 上报某域名命中封禁（429 / 反爬拦截），对该域名整体退避
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="reason">封禁原因</param>
    /// <param name="retryAfterSeconds">站点在 <c>Retry-After</c> 里要求的等待秒数，没有则为 null</param>
    public void ReportDomainBlock(string domain, string reason, double? retryAfterSeconds = null)
    {
        if (string.IsNullOrEmpty(domain))
        {
            return;
        }

        var requested = retryAfterSeconds is { } seconds && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : (TimeSpan?)null;

        var outcome = _delayManager.ReportBlock(domain, requested);

        var cooldown = outcome.Effective > TimeSpan.Zero
            ? outcome.Effective
            : _delayManager.GetBlockCooldown(domain);

        if (cooldown > TimeSpan.Zero)
        {
            _logger.LogWarning(
                "域名 {Domain} 触发封禁退避，{Seconds:F0} 秒内不再请求该域名（原因：{Reason}）",
                domain,
                cooldown.TotalSeconds,
                reason);
        }

        // 下面两条只在"站点要求真的改变了结果"时才打：站点要求比配置小时不啰嗦，
        // 否则每次 429 都会多出一行"站点要求 2s、按配置 15s 执行"，日志很快就没人看了
        if (outcome.RaisedByServer)
        {
            _logger.LogInformation(
                "站点在 Retry-After 里要求等待 {Requested:F1}s，域名 {Domain} 的冷却按 {Effective:F1}s 执行（配置算出 {Configured:F1}s）",
                outcome.RequestedSeconds ?? 0,
                domain,
                outcome.Effective.TotalSeconds,
                outcome.ConfiguredSeconds);
        }

        if (outcome.ClampedByMax)
        {
            _logger.LogWarning(
                "站点要求等待 {Requested:F0}s，超过 MaxCooldownSeconds，域名 {Domain} 按上限 {Effective:F0}s 冷却——这是已知偏差，恢复可能比站点要求更早",
                outcome.RequestedSeconds ?? 0,
                domain,
                outcome.Effective.TotalSeconds);
        }
    }

    /// <summary>
    /// 上报某域名一次成功，用于逐级解除封禁退避
    /// </summary>
    /// <param name="domain">域名</param>
    public void ReportDomainSuccess(string domain)
    {
        if (string.IsNullOrEmpty(domain))
        {
            return;
        }

        _delayManager.ReportSuccess(domain);
    }

    /// <summary>
    /// 为某个域名设置最小请求间隔（robots.txt 的 Crawl-delay 由引擎解析后交到这里）
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="delay">最小间隔</param>
    /// <remarks>
    /// 这是**覆盖默认值**，不是"再等一会儿"：设置后该域名的节奏就按这个值走。
    /// 调用方负责把配置里的 requestDelay 与站点声明合成一个值再传进来。
    /// </remarks>
    public void SetDomainDelay(string domain, TimeSpan delay)
    {
        if (string.IsNullOrEmpty(domain))
        {
            return;
        }

        _delayManager.SetDelay(domain, delay);
    }

    /// <summary>
    /// 记录某域名"请求已实际发出"
    /// </summary>
    /// <param name="domain">域名</param>
    /// <returns>已完成任务</returns>
    public Task RecordDomainDispatch(string domain)
    {
        if (string.IsNullOrEmpty(domain))
        {
            return Task.CompletedTask;
        }

        return _delayManager.RecordDispatchAsync(domain, "default");
    }

    /// <summary>
    /// 为某个域名设置并发上限
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="maxConcurrency">上限，小于等于 0 时按 1 处理</param>
    public void SetDomainMaxConcurrency(string domain, int maxConcurrency)
    {
        if (string.IsNullOrEmpty(domain))
        {
            return;
        }

        _delayManager.SetMaxConcurrency(domain, maxConcurrency);
    }

    /// <summary>
    /// 按本轮运行配置重置 URL 过滤规则.
    /// </summary>
    /// <param name="allowedDomains">允许的域名；空数组表示不改动.</param>
    /// <param name="blockedPatterns">阻止的正则模式；空数组表示不改动.</param>
    public void ApplyUrlFilter(string[] allowedDomains, string[] blockedPatterns)
    {
        bool hasAllowed = allowedDomains != null && allowedDomains.Length > 0;
        bool hasBlocked = blockedPatterns != null && blockedPatterns.Length > 0;
        if (!hasAllowed && !hasBlocked)
        {
            // 请求体里这两项通常留空：空 == "沿用 appsettings 里解析出来的规则"，
            // 而不是"清空白名单"（清空等于放开所有域名，方向反了）
            _logger.LogInformation("本轮未提供域名白名单/路径黑名单，沿用现有过滤规则");
            return;
        }

        _urlFilter.LoadDomainsConfig(allowedDomains ?? [], blockedPatterns ?? []);
        _logger.LogInformation(
            "URL 过滤规则已按本轮配置重置：白名单 {Allowed} 个域名，黑名单 {Blocked} 条模式",
            allowedDomains?.Length ?? 0,
            blockedPatterns?.Length ?? 0);
    }

    /// <summary>
    /// 设置每域名并发上限.
    /// </summary>
    /// <param name="maxConcurrency">上限，小于等于 0 时按 1 处理.</param>
    public void SetPerDomainConcurrency(int maxConcurrency)
    {
        _delayManager.SetDefaultMaxConcurrency(maxConcurrency);
        _logger.LogInformation(
            "每域名并发上限已设为 {Max}（只影响未单独设置过的域名）",
            maxConcurrency <= 0 ? 1 : Math.Min(maxConcurrency, 64));
    }

    /// <summary>
    /// 设置本轮最多接受的 URL 数（页数预算）.
    /// </summary>
    /// <param name="maxPages">上限，小于等于 0 表示不限制.</param>
    public void SetMaxPages(int maxPages)
    {
        int value = Math.Max(0, maxPages);
        Volatile.Write(ref _maxAcceptedUrls, value);
        Volatile.Write(ref _acceptedUrlCount, 0);
        _logger.LogInformation(
            value > 0 ? "本轮页数上限：{Max}（按被接受进队列的 URL 计）" : "本轮页数不设上限",
            value);
    }

    /// <summary>
    /// 按本轮配置设置默认请求间隔（每域名最小间隔），只收紧不放松.
    /// </summary>
    /// <param name="requested">请求体里的 requestDelay；小于等于 0 表示"没填".</param>
    /// <returns>实际生效的默认间隔.</returns>
    public TimeSpan SetDefaultRequestDelay(TimeSpan requested)
    {
        var effective = _delayManager.SetDefaultRequestDelay(requested);

        if (effective <= TimeSpan.Zero)
        {
            _logger.LogInformation(
                "本轮请求间隔：不限速（appsettings 的 requestDelay 为 0，且请求体 {Requested} 没有更保守的值要收紧）",
                requested);
        }
        else if (effective > requested)
        {
            _logger.LogInformation(
                "本轮请求间隔按 {Effective} 生效：请求体要 {Requested}，不高于现值 {Current}——运行期只收紧不放松",
                effective,
                requested <= TimeSpan.Zero ? "（未填）" : requested,
                effective);
        }
        else
        {
            _logger.LogInformation("本轮请求间隔按 {Effective} 生效（来自请求体 requestDelay）", effective);
        }

        return effective;
    }

    /// <summary>
    /// 标记请求处理失败，未超过重试上限时自动回到队列
    /// </summary>
    /// <param name="request">失败的请求</param>
    /// <param name="reason">失败原因</param>
    /// <param name="retryable">是否允许重试</param>
    /// <returns>是否已重新入队</returns>
    public Task<bool> FailAsync(CrawlRequest request, string reason, bool retryable = true)
    {
        if (request == null || string.IsNullOrEmpty(request.Url))
        {
            return Task.FromResult(false);
        }

        // 无论后续是重投还是进死信，本次占用的域名许可都必须先释放，否则该域名的并发槽会被永久占死
        this.ReleaseDomainPermit(request);

        if (!retryable)
        {
            // 确定性失败（404/410 等）重试也不会有不同结果，直接进死信
            _urlStates[request.Url] = UrlState.Failed;
            Interlocked.Increment(ref _errorCount);
            _logger.LogWarning(
                "URL failed permanently (non-retryable): {Url}, reason: {Reason}",
                request.Url,
                reason);
            return Task.FromResult(false);
        }

        // 预算优先于请求上的旧值：请求对象的 MaxRetries 只有构造默认 3，
        // 不在这里盖掉的话，"本轮 maxRetries=0"仍然会重投 3 次。
        this.ApplyRetryBudget(request);

        if (request.RetryCount >= request.MaxRetries)
        {
            _urlStates[request.Url] = UrlState.Failed;
            Interlocked.Increment(ref _errorCount);
            _logger.LogWarning(
                "URL failed permanently after {Retries} retries: {Url}, reason: {Reason}",
                request.RetryCount,
                request.Url,
                reason);
            return Task.FromResult(false);
        }

        request.RetryCount++;
        request.StartedAt = null;
        request.QueuedAt = DateTime.UtcNow;

        // 重试请求降一档优先级，避免故障站点反复抢占队头
        request.Priority = Math.Max(1, request.Priority - 1);

        var requeued = this.EnqueueCore(request, request.Url, immediate: true, isRetry: true);
        if (!requeued)
        {
            _urlStates[request.Url] = UrlState.Failed;
            Interlocked.Increment(ref _errorCount);
            return Task.FromResult(false);
        }

        _logger.LogDebug(
            "URL requeued for retry ({Retry}/{Max}): {Url}, reason: {Reason}",
            request.RetryCount,
            request.MaxRetries,
            request.Url,
            reason);

        return Task.FromResult(true);
    }

    /// <summary>
    /// 按本轮运行配置设置每个 URL 的调度重投预算
    /// </summary>
    /// <param name="maxRetries">额外重投次数；null 表示沿用原值（请求上的默认 3）</param>
    /// <remarks>
    /// 这条预算只决定"下载器最终失败之后，调度器还让不让它回队列"，
    /// 与下载器内部的重试循环是两笔独立的账：<c>maxRetries=0</c> 时下载器一次都不重试，
    /// 调度器也不再重投，站点只会看到 1 次请求。
    /// </remarks>
    public void ApplyRetryPolicy(int? maxRetries)
    {
        // 负数按 0 处理：写成 -1 会让判定 <c>RetryCount >= MaxRetries</c> 一开始就成立，
        // 表面是"永不重投"，实际与 0 等价，没必要让配置里出现一个更容易误读的值
        _runMaxRetries = maxRetries is null ? null : Math.Max(0, maxRetries.Value);
    }

    /// <summary>
    /// 清掉上一轮遗留的 URL 状态、队列残留与页数预算
    /// </summary>
    /// <remarks>
    /// 以前这些记录整进程生命周期不清：同一进程里"停止 → 再开始"，所有抓过的种子
    /// 都会因为"已在 _urlStates 里"被 <see cref="EnqueueCore"/> 拒收，接口仍回"已启动"，
    /// 面板上只看到"启动了、一页没抓"。去重那边早有单轮清理，这里补调度器这一半。
    /// </remarks>
    public void ResetRunState()
    {
        _queueLock.EnterWriteLock();
        try
        {
            _urlStates.Clear();
            _completionOrder.Clear();
            _priorityQueue.Clear();
            _delayedQueue.Clear();
            Interlocked.Exchange(ref _acceptedUrlCount, 0);
        }
        finally
        {
            _queueLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// 把本轮预算盖到请求对象上
    /// </summary>
    /// <param name="request">即将入队或重投的请求</param>
    private void ApplyRetryBudget(CrawlRequest request)
    {
        if (_runMaxRetries is int budget)
        {
            request.MaxRetries = budget;
        }
    }

    /// <summary>
    /// 按完成顺序淘汰已完成记录，保持追踪表规模可控
    /// </summary>
    private void TrimTrackedUrls()
    {
        while (_urlStates.Count > _maxTrackedUrls && _completionOrder.TryDequeue(out var url))
        {
            if (_urlStates.TryGetValue(url, out var state) && state == UrlState.Done)
            {
                _urlStates.TryRemove(url, out _);
            }
        }
    }

    /// <summary>
    /// 标准化URL
    /// </summary>
    /// <param name="url">要标准化的URL</param>
    /// <returns>标准化后的URL</returns>
    private static string NormalizeUrl(string url)
    {
        var trimmed = url.Trim();

        // 无法解析为绝对 HTTP(S) 地址时保持原样，交由后续 Uri 解析处理
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return trimmed;
        }

        // 只对 scheme 与 host 做小写处理，path 与参数值保持原样，避免篡改大小写敏感地址
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Fragment = string.Empty,
        };

        // 去掉默认端口
        if ((builder.Scheme == Uri.UriSchemeHttp && builder.Port == 80) ||
            (builder.Scheme == Uri.UriSchemeHttps && builder.Port == 443))
        {
            builder.Port = -1;
        }

        // 查询参数按键排序去重（键不区分大小写），值保持原样
        var query = uri.Query.TrimStart('?');
        if (query.Length > 0)
        {
            var paramDict = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var param in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separatorIndex = param.IndexOf('=');
                var key = separatorIndex >= 0 ? param[..separatorIndex] : param;
                var value = separatorIndex >= 0 ? param[(separatorIndex + 1)..] : string.Empty;

                // 同名参数保留第一个值
                if (!paramDict.ContainsKey(key))
                {
                    paramDict[key] = value;
                }
            }

            builder.Query = string.Join('&', paramDict.Select(kvp =>
                string.IsNullOrEmpty(kvp.Value) ? kvp.Key : $"{kvp.Key}={kvp.Value}"));
        }

        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// 计算URL的优先级
    /// </summary>
    /// <param name="request">要计算优先级的爬取请求</param>
    /// <returns>计算后的优先级值</returns>
    private int CalculatePriority(CrawlRequest request)
    {
        var priority = request.Priority;

        // 根据深度调整优先级
        priority -= request.Depth * 10;

        // 根据URL模式调整优先级
        if (request.Url.Contains("/article/") || request.Url.Contains("/news/") || request.Url.Contains("/blog/"))
            priority += 10;
        else if (request.Url.Contains("/category/") || request.Url.Contains("/tag/"))
            priority += 5;
        else if (request.Url.EndsWith(".pdf") || request.Url.EndsWith(".doc") || request.Url.EndsWith(".docx"))
            priority += 8;

        // 根据域名重要性调整优先级
        var domain = new Uri(request.Url).Host;
        if (IsHighPriorityDomain(domain))
            priority += 15;

        // 根据域名性能数据动态调整优先级
        if (_domainPerformanceData.TryGetValue(domain, out var performanceData))
        {
            lock (performanceData)
            {
                // 下载速度越快，优先级越高（每快100ms增加1优先级）
                if (performanceData.AverageDownloadTimeMs > 0)
                {
                    var speedBonus = (int)((1000 - Math.Min(1000, performanceData.AverageDownloadTimeMs)) / 100);
                    priority += speedBonus;
                }

                // 错误率越高，优先级越低（错误率每增加10%降低2优先级）
                var errorPenalty = (int)(performanceData.ErrorRate * 20);
                priority -= errorPenalty;

                // 连续错误的域名进一步降低优先级
                if (performanceData.LastSuccessTime < performanceData.LastErrorTime &&
                    performanceData.ErrorCount > 3)
                {
                    priority -= 5;
                }
            }
        }

        // 根据队列等待时间调整优先级（避免饥饿）
        if (request.QueuedAt.HasValue)
        {
            var waitTime = DateTime.UtcNow - request.QueuedAt.Value;
            priority += (int)(waitTime.TotalSeconds / 10); // 每等待10秒增加1优先级
        }

        return Math.Max(1, priority);
    }

    /// <summary>
    /// 判断是否为高优先级域名
    /// </summary>
    /// <param name="domain">域名</param>
    /// <returns>如果是高优先级域名则返回true，否则返回false</returns>
    private static bool IsHighPriorityDomain(string domain)
    {
        // 示例高优先级域名列表
        var highPriorityDomains = new[] { "example.com", "news.example.com", "blog.example.com" };
        return highPriorityDomains.Contains(domain, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 获取请求类型
    /// </summary>
    /// <param name="request">爬取请求</param>
    /// <returns>请求类型</returns>
    private static string GetRequestType(CrawlRequest request)
    {
        if (request.Url.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            return "pdf";
        if (request.Url.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
            request.Url.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            request.Url.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            return "image";
        if (request.Url.Contains("/api/", StringComparison.OrdinalIgnoreCase))
            return "api";
        return "html";
    }

    /// <summary>
    /// 生成任务ID
    /// </summary>
    /// <param name="domain">域名</param>
    /// <returns>唯一任务ID</returns>
    private string GenerateTaskId(string domain)
    {
        var counter = _taskCounter.AddOrUpdate(domain, 1, (_, current) => current + 1);
        return $"{TaskIdPrefix}{domain.Replace('.', '_')}_{DateTime.UtcNow.Ticks}_{counter}";
    }

    /// <summary>
    /// 关闭组件
    /// </summary>  
    public async Task ShutdownAsync()
    {
        // 关闭前落一次全量快照，保证下次启动能跳过已完成的 URL
        await this.SaveSnapshotAsync();

        // 停机时可能还有请求在飞、拿不到 Complete/Fail 回调；不释放这些域名许可，
        // 同一个调度器复用（或引擎重启）时该域名的并发槽会一直被占着。
        foreach (var permit in _domainPermits.ToArray())
        {
            if (_domainPermits.TryRemove(permit.Key, out var domain))
            {
                _delayManager.ReleaseConcurrencyPermit(domain);
            }
        }

        _logger.LogInformation("PriorityScheduler shutting down. Processed {Count} URLs.", ProcessedCount);
    }

    /// <summary>
    /// 每完成一定数量 URL 落一次快照，避免每条都写盘
    /// </summary>
    /// <returns>快照写入任务</returns>
    private async Task MaybeSaveSnapshotAsync()
    {
        if (_snapshotStore == null)
        {
            return;
        }

        if (Interlocked.Increment(ref _completedSinceSnapshot) % SnapshotEveryNCompletions != 0)
        {
            return;
        }

        await this.SaveSnapshotAsync();
    }

    /// <summary>
    /// 把已完成与最终失败的 URL 写入快照文件
    /// </summary>
    /// <returns>写入完成的任务</returns>
    private async Task SaveSnapshotAsync()
    {
        if (_snapshotStore == null)
        {
            return;
        }

        await _snapshotGate.WaitAsync();
        try
        {
            var entries = new List<UrlStateSnapshotStore.SnapshotEntry>();
            foreach (var pair in _urlStates)
            {
                if (pair.Value is UrlState.Done or UrlState.Failed)
                {
                    entries.Add(new UrlStateSnapshotStore.SnapshotEntry
                    {
                        Url = pair.Key,
                        State = (int)pair.Value,
                    });
                }
            }

            await _snapshotStore.SaveAsync(entries);
            Interlocked.Exchange(ref _completedSinceSnapshot, 0);
            _logger.LogDebug("Saved URL state snapshot with {Count} entries", entries.Count);
        }
        catch (Exception ex)
        {
            // 落盘失败不应影响爬取主流程
            _logger.LogWarning(ex, "Failed to save URL state snapshot to {Path}", this.StateFilePath);
        }
        finally
        {
            _snapshotGate.Release();
        }
    }

    /// <summary>
    /// 获取域名统计信息
    /// </summary>
    /// <returns>域名统计信息字典</returns>
    public async Task<IDictionary<string, DomainStatistics>> GetDomainStatisticsAsync()
    {
        var result = new Dictionary<string, DomainStatistics>();

        foreach (var domainPerformance in _domainPerformanceData)
        {
            var domain = domainPerformance.Key;
            var performanceData = domainPerformance.Value;

            lock (performanceData)
            {
                var stats = new DomainStatistics
                {
                    UrlsDiscovered = 0, // 此数据未在当前实现中跟踪
                    UrlsProcessed = performanceData.TotalRequests,
                    SuccessCount = performanceData.SuccessCount,
                    ErrorCount = performanceData.ErrorCount,
                    TotalDownloadSize = performanceData.TotalBytesDownloaded,
                    AverageDownloadTimeMs = performanceData.AverageDownloadTimeMs
                };

                result.Add(domain, stats);
            }
        }

        await Task.CompletedTask;
        return result;
    }
}