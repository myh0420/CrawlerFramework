// <copyright file="AdvancedDownloader.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerDownloader
{
    using System;
    using System.Buffers;
    using System.Collections.Concurrent;
    using System.IO;
    using System.IO.Compression;
    using System.Net;
    using System.Net.Http;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerCore.AntiBot;
    using CrawlerFramework.CrawlerCore.ErrorHandling;
    using CrawlerFramework.CrawlerCore.Exceptions;
    using CrawlerFramework.CrawlerCore.Export;
    using CrawlerFramework.CrawlerCore.Metrics;
    using CrawlerFramework.CrawlerCore.Retry;
    using CrawlerFramework.CrawlerCore.Robots;
    using CrawlerFramework.CrawlerCore.Services;
    using CrawlerFramework.CrawlerCore.Utils;
    using CrawlerFramework.CrawlerDownloader.Services;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerEntity.Enums;
    using CrawlerFramework.CrawlerEntity.Models;
    using CrawlerFramework.CrawlerEntity.Storage;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.Extensions.Logging;
    using OpenTelemetry.Trace;

    /// <summary>
    /// 高级下载器，用于异步下载URL内容.
    /// </summary>
    public class AdvancedDownloader : IDownloader, IPlugin, IRobotsPolicySink, IRequestTimeoutSink, IFollowRedirectSink, IProxyConfigSink, IDownloadPolicySink, IRetryPolicySink, IRedirectPolicySink, IAntiBotDetectionSink, IRunCancellationSink
    {
        /// <summary>
        /// 初始化AdvancedDownloader类的新实例.
        /// </summary>
        /// <remarks>
        /// 不是 readonly：<see cref="ShutdownAsync"/> 会把它释放掉，同一个进程里再次启动爬虫时
        /// 必须换一个新的实例，否则每个请求都是 ObjectDisposedException.
        /// </remarks>
        private SimpleHttpClientManager httpClientManager;

        /// <summary>
        /// 重建客户端管理器用的工厂；为空时无法在重启后恢复下载能力.
        /// </summary>
        private readonly Func<SimpleHttpClientManager>? httpClientManagerFactory;

        /// <summary>
        /// 客户端管理器是否已被 <see cref="ShutdownAsync"/> 释放.
        /// </summary>
        private bool httpClientManagerDisposed;

        /// <summary>
        /// 日志记录器.
        /// </summary>
        private readonly ILogger<AdvancedDownloader> logger;

        /// <summary>
        /// 用户代理服务.
        /// </summary>
        private readonly RotatingUserAgentService? userAgentService;

        /// <summary>
        /// 代理管理器.
        /// </summary>
        private readonly ProxyManager? proxyManager;

        /// <summary>
        /// 反爬虫检测服务.
        /// </summary>
        private readonly AntiBotDetectionService? antiBotService;

        /// <summary>
        /// 反爬规避服务.
        /// </summary>
        private readonly IAntiBotEvasionService? antiBotEvasionService;

        /// <summary>
        /// 重试策略.
        /// </summary>
        private readonly AdaptiveRetryStrategy? retryStrategy;

        /// <summary>
        /// Robots.txt解析器.
        /// </summary>
        private readonly RobotsTxtParser? robotsTxtParser;

        /// <summary>
        /// 指标服务.
        /// </summary>
        private readonly CrawlerMetrics? metrics;

        /// <summary>
        /// 错误处理服务.
        /// </summary>
        private readonly IErrorHandlingService? errorHandlingService;

        /// <summary>
        /// 代理 HttpClient 缓存上限，超出后按最久未使用淘汰.
        /// </summary>
        /// <remarks>
        /// 每个代理对应一个 HttpClient 和底层 handler，长期运行且代理池轮换时会持续增长，
        /// 这里用容量上限加 LRU 淘汰，避免内存只增不减。
        /// </remarks>
        private const int MaxCachedProxyClients = 64;

        /// <summary>
        /// 下载器内部重试时愿意遵守的 <c>Retry-After</c> 上限（秒）.
        /// </summary>
        /// <remarks>
        /// 这个等待发生在 worker 里，整段时间该 worker 不能干别的：不封顶的话，
        /// 一个 <c>Retry-After: 3600</c> 就能把一个 worker 占住一小时。60 秒是取舍，
        /// 超出部分交给域名级冷却（它有 <c>MaxCooldownSeconds</c> 管着，而且不占 worker）。
        /// </remarks>
        private const double MaxHonoredRetryAfterSeconds = 60;

        /// <summary>
        /// 单次请求的响应头等待预算；0 表示不额外设限（只靠客户端自身的 timeout）.
        /// </summary>
        private TimeSpan requestTimeout = TimeSpan.Zero;

        /// <summary>
        /// 手动跟随重定向的最大跳数（与原 handler 的 MaxAutomaticRedirections 对齐）；
        /// 请求体 / 配置里能改，这里是没表态时的兜底.
        /// </summary>
        private const int MaxManualRedirects = 5;

        /// <summary>
        /// 本轮跨主机跳转的态度；默认 <c>Follow</c> = 历史行为（只记日志，不拦）.
        /// </summary>
        private CrossHostRedirectPolicy runCrossHostRedirectPolicy = CrossHostRedirectPolicy.Follow;

        /// <summary>
        /// 本轮跨主机白名单（仅在 <c>AllowList</c> 策略下参与判定）.
        /// </summary>
        private string[]? runAllowedRedirectHosts;

        /// <summary>
        /// 本轮单链跳数上限；null = 用 <see cref="MaxManualRedirects"/>.
        /// </summary>
        private int? runMaxRedirects;

        /// <summary>
        /// 本轮是否跟随重定向；默认跟随，对齐旧的 handler 自动跟随行为.
        /// </summary>
        private volatile bool followRedirects = true;

        /// <summary>
        /// 代理客户端缓存，按代理地址组织，带活跃计数与最近使用时间.
        /// </summary>
        private readonly ConcurrentDictionary<string, ProxyClientEntry> proxyClientCache = new();

        /// <summary>
        /// 数据导出服务.
        /// </summary>
        private readonly DataExportService? dataExporter; // 添加这个字段

        /// <summary>
        /// 信号量，用于控制并发请求数.
        /// </summary>
        private readonly SemaphoreSlim semaphore;

        /// <summary>
        /// 是否使用代理.
        /// </summary>
        private bool useProxies;

        /// <summary>
        /// 代理不可用时是否放行直连（默认 false：拒绝，避免把真实出口 IP 交出去）.
        /// </summary>
        private bool allowDirectFallback;

        /// <summary>
        /// "没有可用代理"只报一次，避免每个 URL 刷一条 Error.
        /// </summary>
        private int proxyExhaustedWarned;

        /// <summary>
        /// "已按允许直连放行"只报一次.
        /// </summary>
        private int directFallbackWarned;

        /// <summary>
        /// 配置.
        /// </summary>
        private readonly AdvancedCrawlConfiguration config;

        /// <summary>
        /// 内容块存储（大文件 / 二进制落盘，库里只存路径）.
        /// </summary>
        private readonly ContentBlobStore blobStore;

        // 完整的构造函数

        /// <summary>
        /// Initializes a new instance of the <see cref="AdvancedDownloader"/> class.
        /// 初始化AdvancedDownloader类的新实例.
        /// </summary>
        /// <param name="logger">日志记录器.</param>
        /// <param name="config">高级爬取配置.</param>
        /// <param name="httpClientManager">HTTP客户端管理器.</param>
        /// <param name="userAgentService">用户代理服务.</param>
        /// <param name="proxyManager">代理管理器.</param>
        /// <param name="errorHandlingService">错误处理服务.</param>
        /// <param name="antiBotService">反爬虫检测服务.</param>
        /// <param name="antiBotEvasionService">反爬规避服务.</param>
        /// <param name="retryStrategy">重试策略.</param>
        /// <param name="robotsTxtParser">Robots.txt解析器.</param>
        /// <param name="metrics">指标服务.</param>
        /// <param name="dataExporter">数据导出服务.</param>
        /// <param name="blobStore">内容块存储，为空时使用数据目录下的默认 blobs.</param>
        /// <param name="httpClientManagerFactory">重建客户端管理器用的工厂；传入后停止再启动可以继续下载.</param>
        /// <remarks>
        /// 此构造函数用于初始化AdvancedDownloader类的新实例。
        /// 它接受多个参数，包括日志记录器、高级爬取配置、HTTP客户端管理器、用户代理服务、代理管理器、错误处理服务、反爬虫检测服务、反爬规避服务、重试策略、Robots.txt解析器、指标服务和数据导出服务。
        /// 构造函数会根据配置初始化并发请求数、超时时间、信号量、是否使用代理等属性。
        /// 它还会根据配置添加代理到代理管理器中。.
        /// </remarks>
        public AdvancedDownloader(
            ILogger<AdvancedDownloader> logger,
            AdvancedCrawlConfiguration config,
            SimpleHttpClientManager httpClientManager,
            RotatingUserAgentService userAgentService,
            ProxyManager proxyManager,
            IErrorHandlingService? errorHandlingService = null,
            AntiBotDetectionService? antiBotService = null,
            IAntiBotEvasionService? antiBotEvasionService = null,
            AdaptiveRetryStrategy? retryStrategy = null,
            RobotsTxtParser? robotsTxtParser = null,
            CrawlerMetrics? metrics = null,
            DataExportService? dataExporter = null,
            ContentBlobStore? blobStore = null,
            Func<SimpleHttpClientManager>? httpClientManagerFactory = null)
        {
            this.logger = logger;
            this.config = config;
            this.httpClientManager = httpClientManager;
            this.httpClientManagerFactory = httpClientManagerFactory;
            this.userAgentService = userAgentService;
            this.proxyManager = proxyManager;
            this.errorHandlingService = errorHandlingService;
            this.antiBotService = antiBotService;
            this.antiBotEvasionService = antiBotEvasionService;
            this.retryStrategy = retryStrategy;
            this.robotsTxtParser = robotsTxtParser;
            this.metrics = metrics;
            this.dataExporter = dataExporter;
            this.blobStore = blobStore ?? new ContentBlobStore();
            this.useProxies = config.ProxySettings?.Enabled ?? false;

            this.RespectRobotsTxt = config.RespectRobotsTxt;
            this.semaphore = new SemaphoreSlim(config.MaxConcurrentTasks);

            // 配置代理
            if (this.useProxies && config.ProxySettings?.ProxyUrls != null)
            {
                foreach (var proxyUrl in config.ProxySettings.ProxyUrls)
                {
                    this.proxyManager.AddProxyFromString(proxyUrl);
                }
            }

            if (this.proxyManager != null)
            {
                this.proxyManager.ProxyUsageEnabled = this.useProxies;
            }

            // 开关打开但依赖没注入时，原来的实现会静默跳过校验，使用者以为合规检查生效其实没有
            if (config.RespectRobotsTxt && this.robotsTxtParser == null)
            {
                this.logger.LogWarning(
                    "RespectRobotsTxt 已开启，但未注入 RobotsTxtParser，robots.txt 校验实际被跳过");
            }

            if (config.EnableAntiBotDetection == true && this.antiBotService == null)
            {
                this.logger.LogWarning(
                    "EnableAntiBotDetection 已开启，但未注入 AntiBotDetectionService，反爬检测实际被跳过");
            }
        }

        /// <summary>
        /// Gets or sets 构造函数.
        /// </summary>
        public int ConcurrentRequests { get; set; } = 10;

        /// <summary>
        /// Gets or sets 超时时间.
        /// </summary>
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Gets or sets 单次请求的响应头等待预算；<see cref="TimeSpan.Zero"/> 表示不额外设限.
        /// </summary>
        /// <remarks>
        /// <para>
        /// 不能直接改 <c>HttpClient.Timeout</c>：那个属性在发出第一个请求之后就会抛
        /// <see cref="InvalidOperationException"/>，而客户端是 DI 建好、跨轮复用的。
        /// 这里用每次请求一个 <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> 来兜，
        /// 所以能在每轮 <c>StartAsync(config)</c> 时换值。
        /// </para>
        /// <para>
        /// 赋值时同步把 <see cref="Timeout"/>（正文每次读的空闲上限）也设成同一个值：
        /// 否则"超时 2 秒"只挡得住不返回响应头的站点，挡不住一个大响应慢慢滴。
        /// </para>
        /// </remarks>
        public TimeSpan RequestTimeout
        {
            get => this.requestTimeout;
            set
            {
                var normalized = value <= TimeSpan.Zero ? TimeSpan.Zero : this.ClampRequestTimeout(value);
                this.requestTimeout = normalized;

                if (normalized > TimeSpan.Zero)
                {
                    this.Timeout = normalized;
                }
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether 本轮是否跟随 3xx 重定向（默认跟随）.
        /// </summary>
        /// <remarks>
        /// <para>
        /// 为 false 时不在下载器里跟随，3xx 原样返回给调用方，由 <c>DownloadInternalAsync</c>
        /// 记成 <c>ErrorType=Redirect</c> 的确定失败（附 Location），不参与重试。
        /// </para>
        /// <para>
        /// 默认 true 是为了对齐旧行为（handler 的 <c>AllowAutoRedirect</c>）。区别在于现在是自己跟：
        /// 跳数有上限、每一跳都重新解析相对地址、跨主机会留日志、https→http 降级直接拒绝。
        /// </para>
        /// </remarks>
        public bool FollowRedirects
        {
            get => this.followRedirects;
            set => this.followRedirects = value;
        }

        /// <summary>
        /// Gets or sets 文本类正文一次性读取的最大字节数（默认 8MB）。超过后截断并置 IsTruncated.
        /// </summary>
        public long MaxContentBytes { get; set; } = 8L * 1024 * 1024;

        /// <summary>
        /// Gets or sets 允许直接放进 RawData 的最大字节数（默认 1MB）。再大就落盘，库里只存路径.
        /// </summary>
        public long MaxInlineBytes { get; set; } = 1L * 1024 * 1024;

        /// <summary>
        /// Gets or sets a value indicating whether 文本正文是否连原始字节一起塞进 RawData（默认 false）.
        /// </summary>
        /// <remarks>
        /// 文本页面的 <c>Content</c> 与 RawData 是同一份内容的两份表示。默认只保留解码后的字符串；
        /// 打开后才会在超过 <see cref="MaxInlineBytes"/> 时把字节落到 blobs。库内默认值与
        /// <c>DownloadsConfig.IncludeRawData</c> 保持一致，避免"没配就悄悄换行为"。
        /// </remarks>
        public bool IncludeRawData { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether 请求里是否声明 <c>Accept-Encoding</c>（默认 true）.
        /// </summary>
        /// <remarks>
        /// 关掉时发 <c>identity</c> 而不是干脆不发这个头：不发的话某些 CDN 仍会按自己的策略压缩，
        /// 而下载器是**手动**按 <c>Content-Encoding</c> 解压的（handler 没有开
        /// <c>AutomaticDecompression</c>），"以为关了压缩、实际收到压缩体"会直接解码失败。
        /// 显式声明 <c>identity</c> 才是"我要求未压缩"的可验证写法。
        /// </remarks>
        public bool EnableCompression { get; set; } = true;

        /// <summary>
        /// Gets or sets 本轮有效的最大重试次数；<c>null</c> 表示用构造配置里的值.
        /// </summary>
        /// <remarks>
        /// 重试循环读的是 <c>this.config.RetryPolicy.MaxRetries</c>，而 <c>this.config</c> 是 DI 启动时
        /// 那份配置：请求体换来的值不经过这里就永远不影响循环。存成可空字段而不是直接改
        /// <c>this.config</c>，是为了让"请求体没表态"与"明确写 0"保持可区分，也让同一实例
        /// 在下一轮 start 时能干净地回落到配置值。
        /// </remarks>
        private int? runMaxRetries;

        /// <summary>
        /// 本轮退避参数（null = 全都没表态，沿用历史实现）.
        /// </summary>
        private RetryBackoff? runBackoff;

        /// <summary>
        /// 本轮的可重试状态码白名单（null = 没表态，回落到配置那份）.
        /// </summary>
        private IReadOnlyList<string>? runRetryableStatusCodes;

        /// <summary>
        /// 本轮取消令牌；默认 <see cref="CancellationToken.None"/>，即历史行为（退避不可中断）.
        /// </summary>
        /// <remarks>
        /// <para>
        /// 第 129 项：重试退避的 <c>Task.Delay</c> 以前不带令牌，<c>stop</c> 发出的取消对它无效，
        /// 只能等生命周期里那个 30 秒兜底 —— 实测一次 stop 要 21.2 秒才返回 200。
        /// </para>
        /// <para>
        /// 与 <c>runMaxRetries</c> / <c>runBackoff</c> 同一套"运行态覆盖"模式：引擎每轮 Start 注入，
        /// Stop 之后置回 None；未注入时行为与升级前逐字一致。
        /// </para>
        /// </remarks>
        private CancellationToken runCancellationToken = CancellationToken.None;

        /// <summary>
        /// Gets 本轮已落地的重试次数（仅测试读取；null 表示沿用配置）.
        /// </summary>
        internal int? RunMaxRetriesForTest => this.runMaxRetries;

        /// <summary>
        /// Gets 本轮生效的可重试状态码白名单（仅测试读取；空表示没表态、走黑名单）.
        /// </summary>
        internal IReadOnlyList<string>? RunRetryableStatusCodesForTest => this.ResolveRetryableStatusCodes();

        /// <summary>
        /// Gets 本轮已落地的退避参数（仅测试读取；null 表示沿用历史实现）.
        /// </summary>
        internal RetryBackoff? RunBackoffForTest => this.runBackoff;

        /// <summary>
        /// Gets 本轮已落地的跨主机策略（仅测试读取）.
        /// </summary>
        internal CrossHostRedirectPolicy CrossHostPolicyForTest => this.runCrossHostRedirectPolicy;

        /// <summary>
        /// Gets 本轮已落地的跨主机白名单（仅测试读取；null 表示沿用配置）.
        /// </summary>
        internal IReadOnlyList<string>? AllowedRedirectHostsForTest => this.runAllowedRedirectHosts;

        /// <summary>
        /// Gets 本轮已落地的跳数上限（仅测试读取；null 表示沿用 5）.
        /// </summary>
        internal int? RunMaxRedirectsForTest => this.runMaxRedirects;

        /// <summary>
        /// Gets 实际生效的跳数上限.
        /// </summary>
        internal int EffectiveMaxRedirects => this.runMaxRedirects ?? MaxManualRedirects;

        /// <summary>
        /// Gets or sets 单个文件落盘的大小上限（默认 64MB）。超过即按 413 确定性失败，不重试、不留分片.
        /// </summary>
        /// <remarks>
        /// 这挡的是"内容本身合法但大到没意义"的响应（视频、镜像、超大压缩包）：
        /// 不设上限时一个 5GB 的链接会把磁盘写满，而且失败后每轮重试还要再下一次。
        /// </remarks>
        public long MaxFileBytes { get; set; } = 64L * 1024 * 1024;

        /// <summary>
        /// Gets or sets 断点分片的保留时长（默认 24 小时），超期分片在初始化时回收.
        /// </summary>
        public TimeSpan PartialRetention { get; set; } = TimeSpan.FromHours(24);

        /// <summary>
        /// Gets or sets a value indicating whether 请求前是否按 robots.txt 校验.
        /// </summary>
        /// <remarks>
        /// 构造时取 DI 里那份配置的默认值；引擎在每次 <c>StartAsync(config)</c> 时会把请求体里的开关同步过来，
        /// 否则"请求体说 false、下载器按 true 抓 robots"这种双份配置的老问题会一直存在。
        /// </remarks>
        public bool RespectRobotsTxt { get; set; }

        /// <summary>
        /// Gets a value indicating whether 当前是否启用代理.
        /// </summary>
        public bool UseProxies => this.useProxies;

        /// <summary>
        /// Gets or sets a value indicating whether 代理不可用时放行直连（默认 false）.
        /// </summary>
        public bool AllowDirectFallback
        {
            get => this.allowDirectFallback;
            set => this.allowDirectFallback = value;
        }

        /// <summary>
        /// 应用运行期代理配置（<c>crawlerConfig:Proxy</c>）；取代构造时那份"只有开关、没有地址"的默认.
        /// </summary>
        /// <param name="enabled">是否启用代理.</param>
        /// <param name="proxyUrls">代理地址列表；空集合表示"启用了但没有代理".</param>
        /// <param name="allowDirectFallback">代理不可用时是否放行直连.</param>
        /// <returns>实际生效的代理数量.</returns>
        public int ApplyProxyOptions(bool enabled, IEnumerable<string> proxyUrls, bool allowDirectFallback)
        {
            return this.ApplyProxyOptionsCore(enabled, proxyUrls, allowDirectFallback, rotation: null);
        }

        /// <summary>
        /// 应用本轮请求体里的 <c>proxySettings</c>（<c>control/start</c> 唯一的代理入口）.
        /// </summary>
        /// <param name="options">本轮代理设置.</param>
        /// <returns>实际生效的代理地址数量.</returns>
        /// <remarks>
        /// 三个字段以前都只有构造函数读（DI 启动那一刻的 appsettings），请求体改不动。
        /// <c>Enabled</c> 为 null 表示"没填"：此时一个字节都不改，否则控制台发个只带 seedUrls 的请求
        /// 就会把运维配好的代理静默关掉。
        /// </remarks>
        public int ApplyProxyConfig(RunProxyOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            if (options.Enabled is null)
            {
                var poolCount = this.proxyManager?.GetAllProxies().Count ?? 0;
                this.logger.LogInformation(
                    "本轮未指定 proxySettings.enabled，沿用当前代理设置：{State}（{Count} 个地址，策略 {Strategy}）",
                    this.useProxies ? "启用" : "关闭",
                    poolCount,
                    this.proxyManager?.Strategy);
                return poolCount;
            }

            if (!options.Enabled.Value)
            {
                if (this.useProxies)
                {
                    this.logger.LogWarning(
                        "本轮请求体关闭了代理（proxySettings.enabled=false）：后续请求直接出网，真实出口 IP 不再被隐藏");
                }
                else
                {
                    this.logger.LogInformation("本轮代理：关闭（proxySettings.enabled=false）");
                }

                return this.ApplyProxyOptionsCore(
                    enabled: false,
                    proxyUrls: [],
                    allowDirectFallback: this.allowDirectFallback,
                    rotation: null,
                    replacePool: false);
            }

            int count = this.ApplyProxyOptionsCore(
                enabled: true,
                proxyUrls: options.ProxyUrls,
                allowDirectFallback: this.allowDirectFallback,
                rotation: options.Strategy);

            this.logger.LogInformation(
                "本轮代理：启用 {Count} 个地址，策略 {Strategy}，代理不可用时{Policy}",
                count,
                options.Strategy,
                this.allowDirectFallback ? "直连" : "拒绝直连（避免暴露真实 IP）");

            return count;
        }

        /// <summary>
        /// 应用本轮下载策略（是否保留原始字节、是否声明压缩）.
        /// </summary>
        /// <param name="options">本轮策略.</param>
        public void ApplyDownloadPolicy(RunDownloadPolicyOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            if (options.IncludeRawData is bool includeRaw)
            {
                var changed = this.IncludeRawData != includeRaw;
                this.IncludeRawData = includeRaw;

                if (includeRaw)
                {
                    // 打开是"更耗存储"的那个方向，必须留下痕迹：blobs 会随页数线性增长
                    this.logger.LogWarning(
                        "本轮保留原始字节（includeRawData=true）：文本页会额外写 blobs，{Policy}",
                        changed ? "存储占用随抓取量增长" : "与当前设置一致（本来就开着）");
                }
                else if (changed)
                {
                    this.logger.LogInformation("本轮不保留原始字节（includeRawData=false）：只存解码后的 Content 与内容指纹");
                }
            }
            else
            {
                this.logger.LogDebug("请求体没有 includeRawData，沿用当前值：{Value}", this.IncludeRawData);
            }

            if (options.EnableCompression is bool enableCompression)
            {
                var changed = this.EnableCompression != enableCompression;
                this.EnableCompression = enableCompression;

                if (!enableCompression)
                {
                    // 关压缩是"更慢更费带宽"的方向，属于运维可能反悔的决定，明说
                    this.logger.LogWarning(
                        "本轮关闭压缩（enableCompression=false）：请求声明 Accept-Encoding: identity，{Policy}",
                        changed ? "带宽与耗时会明显上升" : "与当前设置一致（本来就关着）");
                }
                else if (changed)
                {
                    this.logger.LogInformation("本轮开启压缩协商（enableCompression=true）：请求声明 gzip/deflate/br");
                }
            }
            else
            {
                this.logger.LogDebug("请求体没有 enableCompression，沿用当前值：{Value}", this.EnableCompression);
            }
        }

        /// <summary>
        /// 应用本轮重试设置.
        /// </summary>
        /// <param name="options">本轮设置.</param>
        /// <remarks>
        /// <para>
        /// 退避三个参数在本轮第一次真接上。以前 <c>RetryPolicy</c> 里摆着 1s / 2.0 / 5min，
        /// 但下载器的等待时间来自 <c>ErrorHandlingService.GetRecommendedDelay</c> 里写死的
        /// "错误类型基数 × 1.5^重试次数，60 秒封顶" —— 那三个数字没有任何代码读过。
        /// </para>
        /// <para>
        /// 逐字段回落：请求体 → DI 那份 config → 历史实现。<c>RetryPolicy</c> 的三个字段也改成了
        /// 可空无初值，否则"没表态"会被组件初值（1s/2.0/5min）顶掉，反而把现有部署的退避悄悄改掉。
        /// </para>
        /// <para>
        /// <c>retryableStatusCodes</c> 第 85 项接上：请求体给了就按白名单判，没给就沿用配置那份；
        /// 两份都空则退回 <c>HttpStatusPolicy</c> 的黑名单（升级前行为）。语义细节见
        /// <c>HttpStatusPolicy.IsRetryable</c>。
        /// </para>
        /// </remarks>
        public void ApplyRetryPolicy(RunRetryOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            if (options.MaxRetries is not int requested)
            {
                this.logger.LogDebug(
                    "请求体没有 retryPolicy.maxRetries，沿用配置值：{Value}",
                    this.config.RetryPolicy.MaxRetries ?? 3);
            }
            else
            {
                var effective = Math.Max(0, requested);
                if (effective != requested)
                {
                    this.logger.LogWarning(
                        "retryPolicy.maxRetries={Requested} 是负数，按 0 处理（只打一次，不重试）",
                        requested);
                }

                this.runMaxRetries = effective;
                this.logger.LogInformation(
                    "本轮重试：最多重试 {Count} 次（请求体 retryPolicy.maxRetries，单页最多请求 {Total} 次）",
                    effective,
                    effective + 1);
            }

            this.runBackoff = this.ResolveBackoff(options.Backoff);

            // 只有请求体真的写了才覆盖；没写（null）保留 null，取值时回落到配置那份
            if (options.RetryableStatusCodes is { } codes)
            {
                this.runRetryableStatusCodes = codes;
                this.logger.LogInformation(
                    "本轮可重试状态码：{Count} 项（{Codes}）；空表示退回黑名单判据",
                    codes.Count,
                    codes.Count == 0 ? "空" : string.Join('/', codes));
            }
        }

        /// <summary>
        /// 注入本轮取消令牌：<c>stop</c> 时退避等待据此立刻退出.
        /// </summary>
        /// <param name="token">本轮取消令牌；传 <see cref="CancellationToken.None"/> 表示恢复历史行为.</param>
        public void ApplyRunCancellationToken(CancellationToken token)
        {
            this.runCancellationToken = token;
        }

        /// <summary>
        /// 本轮取消令牌（仅测试读取）.
        /// </summary>
        internal CancellationToken RunCancellationTokenForTest => this.runCancellationToken;

        /// <summary>
        /// 退避参数的逐字段回落：请求体 → DI 那份 config → null（沿用历史实现）.
        /// </summary>
        /// <param name="requested">请求体给的值.</param>
        /// <returns>落地后的退避参数；三个字段都没着落时返回 null.</returns>
        private RetryBackoff? ResolveBackoff(RetryBackoff? requested)
        {
            var initial = requested?.InitialDelay ?? this.config.RetryPolicy.InitialDelay;
            var multiplier = requested?.Multiplier ?? this.config.RetryPolicy.BackoffMultiplier;
            var max = requested?.MaxDelay ?? this.config.RetryPolicy.MaxDelay;

            if (initial is null && multiplier is null && max is null)
            {
                this.logger.LogDebug("请求体与配置都没有退避参数，沿用历史实现（错误类型基数 × 1.5^n，60 秒封顶）");
                return null;
            }

            // 请求体与配置都可能写出反直觉的值，落地前先纠正并说一声：
            // 乘数 < 1 会让"退避"变成"越重试越急"，上限 < 基数会让第一次重试就被削到上限
            if (multiplier is double m && m < 1d)
            {
                this.logger.LogWarning("退避乘数 {Value} 小于 1，按 1 处理（否则越重试等待越短）", m);
                multiplier = 1d;
            }

            var backoff = new RetryBackoff(initial, multiplier, max);
            this.logger.LogInformation(
                "本轮退避：基数 {Initial}、乘数 {Multiplier}、上限 {Max}（未写的字段沿用配置或历史实现）",
                initial is TimeSpan i ? i.TotalSeconds + "s" : "按错误类型",
                multiplier?.ToString("0.##") ?? "1.5",
                max is TimeSpan c ? c.TotalSeconds + "s" : "60s");

            return backoff;
        }

        /// <summary>
        /// 取本轮生效的可重试状态码白名单：请求体 → DI 那份 config.
        /// </summary>
        /// <returns>白名单；null 或空表示没表态，调用方应退回黑名单判据.</returns>
        private IReadOnlyList<string>? ResolveRetryableStatusCodes()
        {
            return this.runRetryableStatusCodes ?? this.config.RetryPolicy.RetryableStatusCodes;
        }

        /// <summary>
        /// 判断这次失败是不是「已经问到答案了」——站点回了一个不该重试的码，或重定向链本身不成立.
        /// </summary>
        /// <param name="exception">本次下载抛出的异常.</param>
        /// <returns>true 表示这是确定性结论，日志按警告记、不再重试.</returns>
        /// <remarks>
        /// <para>
        /// 只用于定日志级别与语义说明，不参与重试判定本身 —— 重试判定仍在
        /// <c>HttpStatusPolicy.IsRetryable</c> 与各状态码专分支里，两处结论必须一致，
        /// 所以这里直接复用同一个判据，不另写一套。
        /// </para>
        /// <para>
        /// 状态码 0（请求没到 HTTP 层）永远不算确定性失败：那可能是 DNS 抖动或连接被拒，
        /// 下次未必如此。<c>HttpStatusPolicy.IsRetryable</c> 对 0 也一律给"可重试"，
        /// 与这里的口径相同。
        /// </para>
        /// </remarks>
        private bool IsDeterminedFailure(Exception exception)
        {
            if (exception is RedirectChainException)
            {
                return true;
            }

            return exception is DownloadException { StatusCode: int statusCode }
                && statusCode > 0
                && !HttpStatusPolicy.IsRetryable(statusCode, this.ResolveRetryableStatusCodes());
        }

        /// <summary>
        /// 本轮是否跑反爬检测；null = 沿用 <see cref="config"/>（appsettings）里的值.
        /// </summary>
        private bool? runAntiBotDetection;

        /// <summary>
        /// Gets 本轮已落地的反爬检测开关（仅测试读取；null 表示沿用配置）.
        /// </summary>
        internal bool? RunAntiBotDetectionForTest => this.runAntiBotDetection;

        /// <summary>
        /// Gets 实际生效的反爬检测开关.
        /// </summary>
        internal bool EffectiveAntiBotDetection => this.runAntiBotDetection ?? this.config.EnableAntiBotDetection == true;

        /// <summary>
        /// 应用本轮反爬检测设置.
        /// </summary>
        /// <param name="options">本轮设置.</param>
        /// <remarks>
        /// 检测的判据原来读 <c>this.config.EnableAntiBotDetection</c>，那份 config 是 DI 启动时
        /// 从 appsettings 装配的，请求体换进来的值到不了这里：写 <c>true</c> 不会开始检测，
        /// 写 <c>false</c> 也关不掉已配好的检测。现在逐字段回落（请求体 → 配置），
        /// 并且没表态时保持原值 —— 缺省 <c>false</c> 不能把 appsettings 的 <c>true</c> 顶掉。
        /// </remarks>
        public void ApplyAntiBotDetection(RunAntiBotOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            this.runAntiBotDetection = options.Enabled;
            var effective = this.EffectiveAntiBotDetection;

            if (options.Enabled is null)
            {
                this.logger.LogDebug(
                    "请求体没有 enableAntiBotDetection，沿用配置值：{Value}",
                    effective);
                return;
            }

            if (!effective)
            {
                this.logger.LogInformation("本轮反爬检测：关闭（请求体 enableAntiBotDetection=false，抓取成功后不做检测）");
                return;
            }

            if (this.antiBotService == null)
            {
                // 与构造期那条警告同一个问题：开关开了但没有服务，检测实际被跳过
                this.logger.LogWarning(
                    "本轮反爬检测：请求体要求开启（enableAntiBotDetection=true），但未注入 AntiBotDetectionService，检测仍被跳过");
                return;
            }

            this.logger.LogInformation("本轮反爬检测：开启（请求体 enableAntiBotDetection=true，抓取成功后检测是否被拦）");
        }

        /// <summary>
        /// 应用本轮重定向策略.
        /// </summary>
        /// <param name="options">本轮策略.</param>
        /// <remarks>
        /// <para>
        /// 跨主机跳转第一次真的能被拦下。以前跳转链只判两件事：协议是不是 http/https、
        /// 是不是 https→http 降级；换了主机只写一条 <c>重定向跨主机</c> 日志就继续发 ——
        /// 也就是说 <c>allowedDomains</c> 拦得住"爬出站外的新链接"，拦不住"站内页面 302 到站外"。
        /// </para>
        /// <para>
        /// 默认仍是照跟：把 <c>allowedDomains</c> 直接套到跳转链上会打断"正文在 CDN 子域"
        /// 这类正常站点，所以限制必须显式打开。
        /// </para>
        /// </remarks>
        public void ApplyRedirectPolicy(RunRedirectOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            var configured = this.config.RedirectPolicy;

            this.runCrossHostRedirectPolicy = this.ResolveCrossHostPolicy(
                options.CrossHostPolicy,
                configured?.CrossHostRedirects);

            var requestedHosts = options.AllowedHosts;
            this.runAllowedRedirectHosts = requestedHosts is { Length: > 0 }
                ? requestedHosts
                : (configured?.AllowedRedirectHosts is { Length: > 0 } configuredHosts ? configuredHosts : null);

            if (options.MaxRedirects is int requestedMax)
            {
                if (requestedMax < 1)
                {
                    this.logger.LogWarning(
                        "redirectPolicy.maxRedirects={Requested} 小于 1，按 1 处理（0 跳等于不跟随，那是 followRedirects=false 的活）",
                        requestedMax);
                    requestedMax = 1;
                }

                this.runMaxRedirects = requestedMax;
            }
            else if (configured?.MaxRedirects is int configuredMax)
            {
                this.runMaxRedirects = configuredMax < 1 ? 1 : configuredMax;
                if (configuredMax < 1)
                {
                    this.logger.LogWarning(
                        "配置里的 redirectPolicy.maxRedirects={Value} 小于 1，按 1 处理",
                        configuredMax);
                }
            }
            else
            {
                this.runMaxRedirects = null;
            }

            if (this.runCrossHostRedirectPolicy == CrossHostRedirectPolicy.Follow)
            {
                this.logger.LogInformation(
                    "本轮跨主机跳转：照跟（只记日志，不拦；要限制请写 redirectPolicy.crossHostRedirects=same-host / allow-list）");
            }
            else
            {
                var hosts = this.runAllowedRedirectHosts ?? [];
                if (this.runCrossHostRedirectPolicy == CrossHostRedirectPolicy.AllowList && hosts.Length == 0)
                {
                    this.logger.LogWarning(
                        "本轮跨主机跳转：allow-list 但白名单为空 —— 所有换主机的跳转都会被拒（等于 same-host 且不看子域）");
                }
                else
                {
                    this.logger.LogInformation(
                        "本轮跨主机跳转：{Policy}（白名单 {Count} 条，单链最多 {Hops} 跳）",
                        CrossHostRedirectPolicies.ToText(this.runCrossHostRedirectPolicy),
                        hosts.Length,
                        this.EffectiveMaxRedirects);
                }
            }
        }

        /// <summary>
        /// 解析跨主机策略：请求体 → 配置 → 历史行为；写错的值按更严的方向处理.
        /// </summary>
        /// <param name="requested">请求体给的那串文本.</param>
        /// <param name="configured">配置里那串文本.</param>
        /// <returns>落地后的策略.</returns>
        private CrossHostRedirectPolicy ResolveCrossHostPolicy(string? requested, string? configured)
        {
            if (!string.IsNullOrWhiteSpace(requested))
            {
                if (CrossHostRedirectPolicies.TryParse(requested, out var fromRequest))
                {
                    return fromRequest;
                }

                // 写错的值不退回 follow：这个策略唯一的用途就是限制，静默退回等于用户以为上了锁
                this.logger.LogError(
                    "redirectPolicy.crossHostRedirects=\"{Value}\" 无法识别（可用 follow / same-host / allow-list），"
                    + "按最严的 same-host 处理：换主机的跳转会被拒，请改配置或请求体",
                    requested);
                return CrossHostRedirectPolicy.SameHost;
            }

            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (CrossHostRedirectPolicies.TryParse(configured, out var fromConfig))
                {
                    return fromConfig;
                }

                this.logger.LogError(
                    "配置里的 redirectPolicy.crossHostRedirects=\"{Value}\" 无法识别，按最严的 same-host 处理",
                    configured);
                return CrossHostRedirectPolicy.SameHost;
            }

            this.logger.LogDebug("请求体与配置都没有 crossHostRedirects，沿用历史行为：跨主机照跟");
            return CrossHostRedirectPolicy.Follow;
        }

        /// <summary>
        /// 判断主机是否落在白名单里（支持 <c>*.example.com</c> 与前缀点写法）.
        /// </summary>
        /// <param name="host">候选主机.</param>
        /// <param name="patterns">白名单条目.</param>
        /// <returns>命中返回 true.</returns>
        /// <remarks>
        /// 只做"标签边界"上的后缀匹配：<c>*.example.com</c> 命中 <c>cdn.example.com</c>，
        /// 但不命中 <c>evil-example.com</c> —— 后者是"字符串以 example.com 结尾"，
        /// 用 <c>EndsWith("example.com")</c> 就会把它放进来。
        /// </remarks>
        internal static bool HostMatchesAny(string host, IReadOnlyList<string>? patterns)
        {
            if (string.IsNullOrEmpty(host) || patterns is null || patterns.Count == 0)
            {
                return false;
            }

            foreach (var raw in patterns)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var pattern = raw.Trim().ToLowerInvariant();
                var wildcard = pattern.StartsWith("*.", StringComparison.Ordinal);
                var suffixForm = !wildcard && pattern.StartsWith(".", StringComparison.Ordinal);
                if (wildcard)
                {
                    pattern = pattern[2..];
                }
                else if (suffixForm)
                {
                    pattern = pattern[1..];
                }

                if (pattern.Length == 0)
                {
                    continue;
                }

                if (string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if ((wildcard || suffixForm)
                    && host.EndsWith("." + pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 跨主机跳转的放行判定.
        /// </summary>
        /// <param name="currentUrl">这一跳的地址.</param>
        /// <param name="next">下一跳地址.</param>
        /// <param name="statusCode">这一跳的状态码.</param>
        /// <param name="hop">这是第几跳.</param>
        /// <returns>允许返回 <c>null</c>；拒绝返回可直接用作异常消息的文本.</returns>
        /// <remarks>
        /// 返回消息而不是就地抛异常，是为了让调用点先 <c>response.Dispose()</c> 再抛：
        /// 跳转链上的每个响应都持有连接，被拒的每一跳漏一条连接，比拒绝本身更难查。
        /// </remarks>
        private string? DescribeCrossHostRejection(string currentUrl, Uri next, int statusCode, int hop)
        {
            var policy = this.runCrossHostRedirectPolicy;
            if (policy == CrossHostRedirectPolicy.Follow)
            {
                return null;
            }

            var fromHost = new Uri(currentUrl).Host;

            if (policy == CrossHostRedirectPolicy.AllowList
                && HostMatchesAny(next.Host, this.runAllowedRedirectHosts))
            {
                this.logger.LogInformation(
                    "重定向跨主机放行（allow-list）：{FromHost} → {ToHost}（第 {Hop} 跳，{Status}）",
                    fromHost,
                    next.Host,
                    hop,
                    statusCode);
                return null;
            }

            var hosts = this.runAllowedRedirectHosts ?? [];
            var reason = policy == CrossHostRedirectPolicy.SameHost
                ? "策略 same-host 只允许同主机跳转"
                : $"策略 allow-list，白名单（{hosts.Length} 条：{string.Join(", ", hosts)}）里没有这个主机";

            return $"拒绝跨主机重定向：{fromHost} → {next.Host}（第 {hop} 跳，HTTP {statusCode}）；{reason}。"
                + "要放行请把主机写进 redirectPolicy.allowedRedirectHosts，或把 crossHostRedirects 改回 follow";
        }

        /// <summary>
        /// 代理设置的落地实现.
        /// </summary>
        /// <param name="enabled">是否启用代理.</param>
        /// <param name="proxyUrls">代理地址列表.</param>
        /// <param name="allowDirectFallback">代理不可用时是否放行直连.</param>
        /// <param name="rotation">轮换策略；null 表示不改.</param>
        /// <param name="replacePool">是否用 <paramref name="proxyUrls"/> 整体替换池子.</param>
        /// <returns>池子里的代理数量.</returns>
        private int ApplyProxyOptionsCore(
            bool enabled,
            IEnumerable<string> proxyUrls,
            bool allowDirectFallback,
            ProxyRotationStrategy? rotation,
            bool replacePool = true)
        {
            ArgumentNullException.ThrowIfNull(proxyUrls);

            // 以前是 enabled || this.useProxies：一旦开过就再也关不掉，
            // 第二轮写 enabled=false 仍在偷偷走代理。请求体是每轮独立的，这里必须如实赋值。
            this.useProxies = enabled;
            this.allowDirectFallback = allowDirectFallback;

            var count = 0;
            if (this.proxyManager != null)
            {
                count = replacePool
                    ? this.proxyManager.ReplaceProxies(proxyUrls)
                    : this.proxyManager.GetAllProxies().Count;

                this.proxyManager.ProxyUsageEnabled = this.useProxies;
                this.proxyManager.AllowDirectFallback = allowDirectFallback;
                if (rotation is ProxyRotationStrategy strategy)
                {
                    this.proxyManager.Strategy = MapRotationStrategy(strategy);
                }
            }

            this.proxyExhaustedWarned = 0;
            this.directFallbackWarned = 0;

            // 配置说"用代理"但一个地址都没有：这是启动期就能判定的死局，别等到第一批 URL 全部失败才发现
            if (this.useProxies && count == 0 && !allowDirectFallback)
            {
                this.logger.LogError(
                    "代理已启用但没有任何代理地址：后续每个请求都会被拒绝（allowDirectFallback=false）。" +
                    "请检查 proxySettings.proxyUrls（请求体）或 crawlerConfig:Proxy:proxyUrls（appsettings），" +
                    "或显式设 allowDirectFallback=true 放行直连");
            }
            else if (this.useProxies && count > 0)
            {
                this.logger.LogInformation(
                    "代理已启用：{Count} 个地址，策略 {Strategy}，代理不可用时{Policy}",
                    count,
                    this.proxyManager?.Strategy,
                    allowDirectFallback ? "直连（allowDirectFallback=true）" : "拒绝直连");
            }

            return count;
        }

        /// <summary>
        /// 把请求体的轮换策略映射到代理池的选择策略.
        /// </summary>
        /// <param name="rotation">请求体里的策略.</param>
        /// <returns>代理池选择策略.</returns>
        /// <remarks>
        /// 两个枚举名字不同但取值重叠（RoundRobin / Random / ByLatency / Sticky），
        /// 这里显式逐项映射而不是强转：以后任一侧加枚举值，强转会静默落到 0 号值。
        /// </remarks>
        private static ProxySelectionStrategy MapRotationStrategy(ProxyRotationStrategy rotation)
        {
            return rotation switch
            {
                ProxyRotationStrategy.Random => ProxySelectionStrategy.Random,
                ProxyRotationStrategy.ByLatency => ProxySelectionStrategy.ByLatency,
                ProxyRotationStrategy.Sticky => ProxySelectionStrategy.Sticky,
                _ => ProxySelectionStrategy.RoundRobin,
            };
        }

        /// <summary>
        /// Gets 内容块存储.
        /// </summary>
        public ContentBlobStore BlobStore => this.blobStore;

        // IPlugin接口实现

        /// <summary>
        /// Gets 插件名称.
        /// </summary>
        public string PluginName => "AdvancedDownloader";

        /// <summary>
        /// Gets 插件版本.
        /// </summary>
        public string Version => "1.0.0";

        /// <summary>
        /// Gets 插件描述.
        /// </summary>
        public string Description => "高级下载器插件，支持代理、重试、反爬虫检测等功能";

        /// <summary>
        /// Gets 插件类型.
        /// </summary>
        public PluginType PluginType => PluginType.Downloader;

        /// <summary>
        /// Gets 插件作者.
        /// </summary>
        public string Author => "CrawlerFramework Team";

        /// <summary>
        /// Gets 插件入口点类型.
        /// </summary>
        public Type EntryPointType => typeof(AdvancedDownloader);

        /// <summary>
        /// Gets 插件优先级（数值越大，优先级越高）.
        /// </summary>
        public int Priority => 10;

        /// <summary>
        /// 异步下载URL内容.
        /// </summary>
        /// <param name="request">下载请求.</param>
        /// <returns>下载结果.</returns>
        /// <remarks>
        /// 此方法用于异步下载URL内容，包括处理重试、Robots.txt检查、反爬虫检测等。
        /// 如果下载成功，则返回包含内容的DownloadResult；否则返回包含错误信息的DownloadResult。.
        /// </remarks>
        public async Task<DownloadResult> DownloadAsync(CrawlRequest request)
        {
            await this.semaphore.WaitAsync();
            try
            {
                return await this.DownloadWithRetryAsync(request);
            }
            finally
            {
                this.semaphore.Release();
            }
        }

        /// <summary>
        /// 异步导出数据到指定文件.
        /// </summary>
        /// <typeparam name="T">数据类型.
        /// </typeparam>
        /// <param name="data">要导出的数据集合.
        /// </param>
        /// <param name="filePath">导出文件的路径.
        /// </param>
        /// <returns>如果导出成功则返回true，否则返回false.
        /// </returns>
        /// <remarks>
        /// 此方法用于异步导出数据到指定文件，支持多种数据类型。
        /// 如果数据导出服务未配置或初始化失败，则返回false。.
        /// </remarks>
        public async Task<bool> ExportDataAsync<T>(IEnumerable<T> data, string filePath)
        {
            if (this.dataExporter == null)
            {
                this.logger.LogWarning("Data export service is not available");
                return false;
            }

            try
            {
                return await this.dataExporter.ExportAsync(data, filePath);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to export data to {FilePath}", filePath);
                return false;
            }
        }

        /// <summary>
        /// 异步初始化下载器.
        /// </summary>
        /// <returns>初始化完成的任务.
        /// </returns>
        /// <remarks>
        /// 此方法用于异步初始化下载器，包括初始化HTTP客户端管理器和数据导出服务。
        /// 如果初始化失败，则记录警告日志。.
        /// </remarks>
        public Task InitializeAsync()
        {
            // 停止过一轮之后再启动：ShutdownAsync 已经 Dispose 过客户端管理器，
            // 不换新的话后面每个请求都会 ObjectDisposedException（实测第二次启动 0 页，日志全是这个异常）
            if (this.httpClientManagerDisposed)
            {
                if (this.httpClientManagerFactory != null)
                {
                    this.httpClientManager = this.httpClientManagerFactory();
                    this.httpClientManagerDisposed = false;
                    this.logger.LogInformation("Recreated HTTP client manager for a new crawl run");
                }
                else
                {
                    this.logger.LogWarning(
                        "HTTP 客户端管理器已在上一轮停止时释放，且没有注入重建工厂：本轮所有下载都会失败");
                }
            }

            // 超期分片没人会来续，初始化时顺手回收，避免中断过的下载永久占磁盘
            var removed = this.blobStore.CleanupStalePartials(this.PartialRetention);
            if (removed > 0)
            {
                this.logger.LogInformation(
                    "Cleaned {Count} stale partial download(s) older than {Age}",
                    removed,
                    this.PartialRetention);
            }

            this.logger.LogInformation("AdvancedDownloader initialized with {ConcurrentRequests} concurrent requests", this.ConcurrentRequests);
            return Task.CompletedTask;
        }

        /// <summary>
        /// 异步关闭下载器.
        /// </summary>
        /// <returns>关闭完成的任务.
        /// </returns>
        /// <remarks>
        /// 此方法用于异步关闭下载器，包括释放HTTP客户端管理器和缓存的代理处理器。.
        /// </remarks>
        public Task ShutdownAsync()
        {
            this.httpClientManager?.Dispose();
            this.httpClientManagerDisposed = true;

            // 释放缓存的代理客户端与处理器
            this.DisposeAllProxyClients();

            this.logger.LogInformation("AdvancedDownloader shutdown");
            return Task.CompletedTask;
        }

        /// <summary>
        /// 释放所有缓存的代理客户端.
        /// </summary>
        private void DisposeAllProxyClients()
        {
            foreach (var address in this.proxyClientCache.Keys.ToArray())
            {
                if (this.proxyClientCache.TryRemove(address, out var entry))
                {
                    entry.Dispose();
                }
            }
        }

        /// <summary>
        /// 租用一个代理客户端，命中缓存则复用，未命中则新建.
        /// </summary>
        /// <param name="proxy">目标代理.</param>
        /// <returns>已标记为使用中的缓存项，用完必须调用 <see cref="ProxyClientEntry.Release"/>.</returns>
        private ProxyClientEntry RentProxyClient(ProxyServer proxy)
        {
            var entry = this.proxyClientCache.GetOrAdd(proxy.Address, address =>
            {
                // allowAutoRedirect 必须关掉：跟随是下载器自己做（跳数上限 / 跨主机日志 / 拒绝 https→http 降级），
                // 交给 handler 自动跟的话，请求体里的 followRedirects 在代理这条路上等于没配
                var handler = this.proxyManager!.CreateHttpClientHandler(proxy, allowAutoRedirect: false);

                // disposeHandler 置 false：handler 由缓存项统一释放，避免 HttpClient 提前把共享 handler 干掉
                var client = new HttpClient(handler, disposeHandler: false)
                {
                    Timeout = this.Timeout,
                };

                return new ProxyClientEntry(address, client, handler);
            });

            entry.Rent();
            this.TrimProxyClientCache();
            return entry;
        }

        /// <summary>
        /// 移除并释放指定代理的缓存客户端，用于代理被判定失败后强制换新连接.
        /// </summary>
        /// <param name="proxyAddress">代理地址.</param>
        private void RemoveProxyClient(string proxyAddress)
        {
            if (this.proxyClientCache.TryRemove(proxyAddress, out var entry))
            {
                entry.Dispose();
                this.logger.LogDebug("Removed cached HttpClient for proxy: {Proxy}", proxyAddress);
            }
        }

        /// <summary>
        /// 缓存超过上限时，按最久未使用顺序淘汰空闲项.
        /// </summary>
        private void TrimProxyClientCache()
        {
            var overflow = this.proxyClientCache.Count - MaxCachedProxyClients;
            if (overflow <= 0)
            {
                return;
            }

            var candidates = this.proxyClientCache
                .Where(pair => pair.Value.ActiveUsers == 0)
                .OrderBy(pair => pair.Value.LastUsedTicks)
                .Take(overflow);

            foreach (var candidate in candidates)
            {
                if (this.proxyClientCache.TryRemove(candidate.Key, out var entry))
                {
                    entry.Dispose();
                    this.logger.LogDebug("Evicted idle proxy client: {Proxy}", candidate.Key);
                }
            }
        }

        /// <summary>
        /// 创建模拟的HttpResponseMessage.
        /// </summary>
        /// <param name="result">下载结果.</param>
        /// <returns>模拟的HttpResponseMessage.</returns>
        /// <remarks>
        /// 此方法用于创建模拟的HttpResponseMessage，用于反爬虫检测。.
        /// </remarks>
        private static HttpResponseMessage CreateMockResponse(DownloadResult result)
        {
            var response = new HttpResponseMessage((System.Net.HttpStatusCode)result.StatusCode);
            foreach (var header in result.Headers)
            {
                response.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return response;
        }

        /// <summary>
        /// 获取内容流（处理压缩）.
        /// </summary>
        /// <param name="response">HTTP响应消息.
        /// </param>
        /// <param name="responseStream">HTTP响应内容的流.
        /// </param>
        /// <returns>处理后的内容流.</returns>
        /// <remarks>
        /// 此方法用于根据Content-Encoding头信息处理HTTP响应内容的流。
        /// 如果包含"gzip"，则返回解压缩后的GZipStream；
        /// 如果包含"deflate"，则返回解压缩后的DeflateStream；
        /// 否则返回原始流。.
        /// </remarks>
        private static Stream GetContentStream(HttpResponseMessage response, Stream responseStream)
        {
            var encodings = response.Content.Headers.ContentEncoding;
            if (encodings.Count == 0)
            {
                return responseStream;
            }

            // .NET 不保证把 "gzip, br" 拆成两条，所以这里自己按逗号切一遍再倒序遍历
            var declared = encodings
                .SelectMany(e => e.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(e => e.Length > 0 && !string.Equals(e, "identity", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (declared.Count == 0)
            {
                return responseStream;
            }

            // 多段编码按声明顺序"从后往前"套：Content-Encoding: gzip, br 表示先 br 后 gzip
            var stream = responseStream;
            for (var i = declared.Count - 1; i >= 0; i--)
            {
                var encoding = declared[i];
                stream = encoding.ToLowerInvariant() switch
                {
                    "gzip" or "x-gzip" => new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true),
                    "deflate" => new DeflateStream(stream, CompressionMode.Decompress, leaveOpen: true),
                    "br" => new BrotliStream(stream, CompressionMode.Decompress, leaveOpen: true),
                    _ => throw new DownloadException(
                        response.RequestMessage?.RequestUri?.ToString() ?? string.Empty,
                        $"服务端返回了不支持的 Content-Encoding: {encoding}；当前只解 gzip / deflate / br。"
                        + "按原始字节入库会把页面存成乱码，所以这里显式失败（必要时把要被信任的编码补进 GetContentStream）。",
                        (int)response.StatusCode),
                };
            }

            return stream;
        }

        /// <summary>
        /// 异步下载URL内容.
        /// </summary>
        /// <param name="request">下载请求.</param>
        /// <returns>下载结果.</returns>
        /// <remarks>
        /// 此方法用于异步下载URL内容，包括处理重试、Robots.txt检查、反爬虫检测等。
        /// 如果下载成功，则返回包含内容的DownloadResult；否则返回包含错误信息的DownloadResult。.
        /// </remarks>
        private async Task<DownloadResult> DownloadWithRetryAsync(CrawlRequest request)
        {
            int retryCount = 0;
            Exception? lastException = null;
            ProxyServer? lastProxy = null;

            // 请求体的 retryPolicy.maxRetries 优先；没表态才回落到 DI 那份配置（再没有就是 3 次）
            var maxRetries = this.runMaxRetries ?? this.config.RetryPolicy.MaxRetries ?? 3;

            // 第 128 项（快速路径）：进循环前先看一眼这个域名的熔断态。
            // 循环**过程中**才打开的熔断由下面那处三态判断覆盖，这里只省掉
            // "已经开了还要先真打一次请求、再判失败" 的那一次流量。
            // IsCircuitOpen 是只读的，不累加连续错误计数，所以可以无条件先查一次。
            if (this.retryStrategy != null)
            {
                string? entryHost = null;
                try
                {
                    entryHost = new Uri(request.Url).Host;
                }
                catch (UriFormatException)
                {
                    // 地址畸形交给后面的正常路径去失败，这里不抢先下结论
                }

                if (!string.IsNullOrEmpty(entryHost) && this.retryStrategy.IsCircuitOpen(entryHost))
                {
                    this.logger.LogWarning(
                        "域名 {Host} 熔断中，未发起请求就直接放弃 {Url}（第 128 项：熔断结论不允许被兜底推翻）",
                        entryHost,
                        request.Url);
                    this.metrics?.RecordUrlFailed(entryHost, "circuit_open");
                    return new DownloadResult
                    {
                        Url = request.Url,
                        IsSuccess = false,
                        ErrorMessage = "域名熔断中，未发起请求",

                        // 第 148 项：这里以前给 Network。可这一次请求**一次都没发出去** ——
                        // 站点那边什么都没收到，把账记成"网络错误"会让人去查网络、查代理、查 DNS。
                        // 真实数据态实测：一轮抓取 7 条死信里 5 条是这种，全堆在"其它网络错误"里。
                        ErrorType = ErrorClassifier.CircuitOpen,
                        RequestId = request.RequestId,
                    };
                }
            }

            while (retryCount <= maxRetries)
            {
                try
                {
                    // 检查 Robots.txt
                    if (this.robotsTxtParser != null && this.RespectRobotsTxt)
                    {
                        var isAllowed = await this.robotsTxtParser.IsAllowedAsync(request.Url);
                        if (!isAllowed)
                        {
                            this.logger.LogWarning("URL blocked by robots.txt: {Url}", request.Url);
                            return new DownloadResult
                            {
                                Url = request.Url,
                                IsSuccess = false,
                                ErrorMessage = "Blocked by robots.txt",
                                StatusCode = 403,
                            };
                        }
                    }

                    var result = await this.DownloadInternalAsync(request);

                    if (result.IsSuccess)
                    {
                        // 检查反爬虫（开关取本轮值：请求体写了就听请求体，没写才用 appsettings）
                        if (this.antiBotService != null && this.EffectiveAntiBotDetection)
                        {
                            var antiBotResult = await this.antiBotService.DetectAsync(
                                CreateMockResponse(result),
                                result.Content);

                            if (antiBotResult.IsBlocked)
                            {
                                this.logger.LogWarning("Anti-bot detected for {Url}: {Reason}", request.Url, antiBotResult.BlockReason);

                                var antiBotException = new AntiBotException(request.Url, true, antiBotResult.BlockReason);
                                bool canRecover = this.errorHandlingService?.CanAutoRecover(antiBotException) ?? false;

                                // 第 128 项：这里原来是 (ShouldRetryAsync(...) || canRecover)，
                                // "||" 的右侧同样能推翻熔断 —— 与下面主路径的 else-if 同一个病，
                                // 只是藏在反爬分支里。改成三态后熔断开口不再被 canRecover 兜回去。
                                // 没有策略实例时给 Deny 而不是 Allow：历史语义是"策略不表态，
                                // 只由 CanAutoRecover 兜底决定"，落到下面的 _ 分支正好还原它。
                                // 给 Allow 等于凭空多出一条"没策略就重试"的路径（实测被单测抓住：
                                // 反爬开关用例里反爬拦截变成重试到预算耗尽、ErrorType 反而丢了）。
                                RetryVerdict antiBotVerdict;
                                try
                                {
                                    antiBotVerdict = this.retryStrategy != null
                                        ? await this.retryStrategy.EvaluateRetryAsync(
                                            new Uri(request.Url).Host,
                                            antiBotException,
                                            retryCount)
                                        : RetryVerdict.Deny;
                                }
                                catch (OperationCanceledException)
                                {
                                    return this.BuildCanceledResult(request, antiBotException, retryCount);
                                }
                                bool antiBotRetry = antiBotVerdict switch
                                {
                                    RetryVerdict.Allow => true,
                                    RetryVerdict.DenyByCircuitOpen => false,
                                    _ => canRecover,
                                };

                                if (antiBotRetry)
                                {
                                    // 反爬错误，自动切换代理
                                    if (this.useProxies && this.proxyManager != null)
                                    {
                                        this.logger.LogInformation("Switching proxy due to anti-bot detection for {Url}", request.Url);

                                        // 可以清除当前代理缓存或直接获取新代理
                                    }

                                    retryCount++;

                                    // 重试预算用尽时会落到循环外的统一失败处理：把这次的反爬异常留给它，
                                    // 否则拦截结论会丢成 ErrorType=Other（实测表现：/errors/statistics 的 antiBotErrors 恒为 0，
                                    // 而页面明明被判了 JS 挑战）
                                    lastException = antiBotException;
                                    continue;
                                }
                                else
                                {
                                    result.IsSuccess = false;
                                    result.ErrorMessage = antiBotResult.BlockReason;

                                    // 标记成反爬拦截而不是普通失败：引擎据此对该域名整体退避
                                    result.ErrorType = "AntiBot";
                                    return result;
                                }
                            }
                        }

                        // 记录成功指标
                        this.metrics?.RecordUrlProcessed(
                            new Uri(request.Url).Host,
                            result.StatusCode,
                            result.ContentLength,
                            result.DownloadTimeMs,
                            0, // parseDurationMs
                            0); // storageDurationMs

                        return result;
                    }
                    else
                    {
                        // 3xx 且本轮关闭了跟随 = 确定失败：同一个 302 重试三次还是 302，
                        // 而且这里有 ErrorType=Redirect 这个更准的判据（302 不在 PermanentFailureStatusCodes 里）
                        if (string.Equals(result.ErrorType, "Redirect", StringComparison.OrdinalIgnoreCase))
                        {
                            this.logger.LogWarning(
                                "Redirect not followed for {Url} (HTTP {Status}), skip remaining retries (attempt {Attempt})",
                                request.Url,
                                result.StatusCode,
                                retryCount + 1);

                            this.metrics?.RecordUrlFailed(new Uri(request.Url).Host, "http_redirect");
                            return result;
                        }

                        // 429 是域名级限流，不是这一页的问题：下载器内部循环重试等于继续顶着限流打，
                        // 直接带着 429 交给引擎，由调度器对该域名整体退避后再来。
                        // 不该重试的 4xx（404/410 等，或白名单之外的任何码）重试不会改变结果，直接返回省掉两轮空转
                        if (!HttpStatusPolicy.IsRetryable(result.StatusCode, this.ResolveRetryableStatusCodes()))
                        {
                            this.logger.LogWarning(
                                "HTTP {Status} for {Url} is not retryable under the current policy, skip remaining retries (attempt {Attempt})",
                                result.StatusCode,
                                request.Url,
                                retryCount + 1);

                            this.metrics?.RecordUrlFailed(new Uri(request.Url).Host, $"http_{result.StatusCode}");
                            return result;
                        }

                        // 下载失败，使用重试策略
                        lastException = new DownloadException(request.Url, result.ErrorMessage, result.StatusCode);
                    }
                }
                catch (Exception ex)
                {
                    lastException = ex;

                    // 第 139 项：日志级别按「谁的责任」定，不按「结果好坏」定。
                    // 站点回 404/405/410/422 这类不该重试的码，是它在正常回答"这里没有这个页面"，
                    // 用 LogError 打出来在默认级别下看着像产品故障 —— 实测被当成 bug 追问过一次
                    // （用户贴的就是这条：fail: Download failed for .../ErrorStats NotFound）。
                    // 重定向链不成立同理：那是站点配置问题，我们的请求本身没错。
                    // 其余（网络抖动、TLS、超时、反爬）仍是 LogError —— 那些才是"这次没走通"。
                    if (this.IsDeterminedFailure(ex))
                    {
                        this.logger.LogWarning(
                            ex,
                            "Download failed for {Url} (attempt {Attempt}): 站点已给出确定结论，不再重试",
                            request.Url,
                            retryCount + 1);
                    }
                    else
                    {
                        this.logger.LogError(ex, "Download failed for {Url} (attempt {Attempt})", request.Url, retryCount + 1);
                    }

                    // 重定向链不成立属于确定失败：同一个 302 循环再打一次还是循环，白烧十几请求
                    if (ex is RedirectChainException)
                    {
                        this.logger.LogWarning(
                            "Redirect chain rejected for {Url}, skip remaining retries: {Reason}",
                            request.Url,
                            ex.Message);
                        break;
                    }

                    // 检查是否可以自动恢复
                    if (this.errorHandlingService != null && this.errorHandlingService.CanAutoRecover(ex))
                    {
                        this.logger.LogInformation("Error can be auto-recovered for {Url}: {ErrorType}", request.Url, this.errorHandlingService.GetErrorType(ex));

                        // 针对反爬错误或网络错误，自动切换代理
                        if (this.useProxies && this.proxyManager != null &&
                            (this.errorHandlingService.GetErrorType(ex) == ErrorType.AntiBot ||
                             this.errorHandlingService.GetErrorType(ex) == ErrorType.Network))
                        {
                            this.logger.LogInformation("Switching proxy due to {ErrorType} error for {Url}", this.errorHandlingService.GetErrorType(ex), request.Url);

                            // 标记当前代理为失败（如果有）
                            if (lastProxy != null)
                            {
                                this.proxyManager.RecordFailure(lastProxy, ex.Message);
                            }

                            // 记录代理切换指标
                            var domain = new Uri(request.Url).Host;
                            this.metrics?.RecordProxySwitch(domain, this.errorHandlingService.GetErrorType(ex).ToString());

                            // 清除当前代理的缓存，强制下次使用新代理
                            if (lastProxy != null)
                            {
                                this.RemoveProxyClient(lastProxy.Address);
                            }
                        }
                    }
                }

                // 429 = 域名在限流我们：下载器内部重试只会继续顶着限流打，而且会掩盖"整域被封"这件事。
                // 直接带着 429 返回，由引擎交给调度器做域名级退避，冷却结束后再重来。
                if (lastException is DownloadException { StatusCode: 429 } tooManyRequests)
                {
                    this.logger.LogWarning(
                        "HTTP 429 for {Url}, skip in-downloader retries and hand over to domain backoff",
                        request.Url);

                    this.metrics?.RecordUrlFailed(new Uri(request.Url).Host, "http_429");
                    return new DownloadResult
                    {
                        Url = request.Url,
                        IsSuccess = false,
                        StatusCode = 429,
                        ErrorMessage = tooManyRequests.Message,
                        ErrorType = "RateLimited",
                        RequestId = request.RequestId,
                        RetryAfterSeconds = tooManyRequests.RetryAfterSeconds,
                    };
                }

                // 416 = 本地分片已经比服务端文件还长（文件被替换或变短）：丢掉分片，下次从 0 重下
                if (lastException is DownloadException { StatusCode: 416 })
                {
                    this.blobStore.DiscardPartial(request.Url);
                    this.logger.LogWarning(
                        "Range not satisfiable for {Url}, discarded partial file and restarting",
                        request.Url);
                    retryCount++;
                    continue;
                }

                // 413 = 超过本地单文件上限：重试只会再下一次同样的字节数，必须直接放弃
                if (lastException is DownloadException { StatusCode: 413 })
                {
                    this.blobStore.DiscardPartial(request.Url);
                    this.logger.LogWarning(
                        "Download of {Url} aborted at client-side MaxFileBytes ({Max} bytes), no retry",
                        request.Url,
                        this.MaxFileBytes);
                    break;
                }

                // 决定是否重试
                string? host = new Uri(request.Url).Host;

                // 状态码不可重试就到此为止 —— 这一道是给「抛异常」那条路径补的。
                // 上面 else 分支里的判定只管「返回结果但 IsSuccess=false」，而 4xx 是
                // DownloadInternalAsync 直接抛 DownloadException 出来的，根本走不到那个 else。
                // 实测：404 的页面被内部重试了两次（attempt 2 等 4.5s、attempt 3 等 6.75s），
                // 三倍流量换同一个 404。第 85 项把白名单接进来时一并补上，否则新语义只覆盖一半路径。
                // 429 / 416 / 413 已在上面各自的专门分支处理，不会走到这里。
                if (lastException is DownloadException { StatusCode: int nonRetryableStatus } statusException
                    && !HttpStatusPolicy.IsRetryable(nonRetryableStatus, this.ResolveRetryableStatusCodes()))
                {
                    this.metrics?.RecordUrlFailed(host, $"http_{nonRetryableStatus}");
                    this.logger.LogWarning(
                        "HTTP {Status} for {Url} is not retryable under the current policy, skip in-downloader retries",
                        nonRetryableStatus,
                        request.Url);

                    return new DownloadResult
                    {
                        Url = request.Url,
                        IsSuccess = false,
                        StatusCode = nonRetryableStatus,
                        ErrorMessage = statusException.Message,
                        RequestId = request.RequestId,
                    };
                }

                bool shouldRetry = false;

                // 第 128 项：熔断的否决权不能被 CanAutoRecover 推翻。
                // 原写法是「策略说 false 之后再看 CanAutoRecover」，而熔断开口时策略返回 false、
                // CanAutoRecover 对 Network/Timeout/AntiBot 一律返回 true，于是日志里
                // "Circuit breaker is open ... skipping retry" 后面紧跟一句
                // "Retrying ... after 8000ms" —— 否决权在原地被兜底翻回去了。
                // 实测那一轮：55 次 Retrying / 17 次熔断跳过 / 0 条进死信 / 128 秒不结束。
                // 没有策略实例时给 Deny 而不是 Allow：历史语义是"策略不表态、只由 CanAutoRecover 兜底"，
                // 落到下面的 _ 分支正好还原它。给 Allow 会让"没注入策略"的部署凭空多出重试。
                RetryVerdict verdict;
                try
                {
                    verdict = !string.IsNullOrEmpty(host) && this.retryStrategy != null
                        ? await this.retryStrategy.EvaluateRetryAsync(
                            host,
                            lastException ?? new Exception("下载失败但未记录到异常详情"),
                            retryCount)
                        : RetryVerdict.Deny;
                }
                catch (OperationCanceledException)
                {
                    // 第 129 项：策略内部的退避等待同样接了本轮令牌，取消会从这里冒上来
                    return this.BuildCanceledResult(request, lastException, retryCount);
                }

                shouldRetry = verdict switch
                {
                    RetryVerdict.Allow => true,

                    // 熔断开口＝整个域名在拒绝我们，单条 URL 的"这类错误可自动恢复"不构成继续打它的理由。
                    // 与引擎层解析失败分支同一语义（CrawlerEngine.Workers.cs 的 retryable 由策略参与决定），
                    // 两层对同一份结论必须理解一致。
                    RetryVerdict.DenyByCircuitOpen => false,

                    // Deny：保留历史行为，错误处理服务认为可恢复就仍然重试
                    _ => lastException != null
                        && this.errorHandlingService != null
                        && this.errorHandlingService.CanAutoRecover(lastException),
                };

                if (shouldRetry)
                {
                    retryCount++;

                    // 获取推荐的重试延迟时间
                    TimeSpan delay = TimeSpan.FromSeconds(1);
                    if (this.errorHandlingService != null)
                    {
                        // runBackoff 为空时 GetRecommendedDelay 与历史行为逐字一致
                        delay = this.errorHandlingService.GetRecommendedDelay(lastException, retryCount, this.runBackoff);
                    }

                    // 站点在 Retry-After 里点名了间隔（多见 503 维护窗口）：按自己的 1s/2s/4s 退避往上撞，
                    // 到点只会再吃一次同样的状态码，还平白多打一次已经吃力的服务
                    if (lastException is DownloadException { RetryAfterSeconds: double retryAfter } && retryAfter > 0)
                    {
                        var honored = Math.Min(retryAfter, MaxHonoredRetryAfterSeconds);
                        if (honored > delay.TotalSeconds)
                        {
                            if (honored < retryAfter)
                            {
                                this.logger.LogWarning(
                                    "站点在 Retry-After 里要求等待 {Requested:F0}s，超过本地封顶 {Cap:F0}s，{Url} 按 {Honored:F0}s 重试——恢复可能比站点要求更早",
                                    retryAfter,
                                    MaxHonoredRetryAfterSeconds,
                                    request.Url,
                                    honored);
                            }
                            else
                            {
                                this.logger.LogInformation(
                                    "站点在 Retry-After 里要求等待 {Honored:F1}s，{Url} 的重试间隔按该值执行（本地退避只给了 {Recommended:F1}s）",
                                    honored,
                                    request.Url,
                                    delay.TotalSeconds);
                            }

                            delay = TimeSpan.FromSeconds(honored);
                        }
                    }

                    this.logger.LogInformation("Retrying {Url} (attempt {Attempt}) after {Delay}ms delay", request.Url, retryCount + 1, delay.TotalMilliseconds);

                    // 等待推荐的延迟时间。
                    // 第 129 项：令牌必须带进来 —— 这一句以前是 stop 唯一打不断的地方，
                    // 取消信号发出去以后只能等生命周期那段 30 秒兜底（实测 21.2 秒）。
                    try
                    {
                        await Task.Delay(delay, this.runCancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return this.BuildCanceledResult(request, lastException, retryCount);
                    }
                }
                else
                {
                    break;
                }
            }

            // 记录失败指标
            this.metrics?.RecordUrlFailed(new Uri(request.Url).Host, lastException?.GetType().Name ?? "Unknown");

            // 使用错误处理服务来处理最终异常
            DownloadResult failure = this.errorHandlingService != null
                ? this.errorHandlingService.HandleDownloadException(request.Url, lastException ?? new Exception("Download failed after all retries"))
                : new DownloadResult
                {
                    Url = request.Url,
                    IsSuccess = false,
                    ErrorMessage = $"All retry attempts failed. Last error: {lastException?.Message}",

                    // 以前这里固定写 0，导致调用方拿不到 413/416 这类真实状态码，只能从文案里猜
                    StatusCode = lastException is DownloadException { StatusCode: int status } ? status : 0,
                };

            // 响应头预算用完必须自己认领一个 ErrorType：统计的 timeoutErrors 和
            // HeadlessFallbackDownloader 的"别再拿浏览器重试一遍"都靠这个标记，
            // 留给调用方从中文文案里正则捞等于没接线。
            // 第 101 项：超时还分两个阶段 —— 等响应头（header）与读正文卡住（body）。
            // 两者处置完全不同：前者说明服务端慢或并发太高，后者是服务端发一半撂挑子。
            // 注意不能只在 ErrorType 为空时认领：IErrorHandlingService 会把没有状态码的
            // DownloadException 判成 Network，于是"等响应头超时"带着 Network 出去，
            // 面板上永远看不到超时。这里按文案覆盖，且只覆盖超时文案，不会碰到 403/429。
            if (!failure.IsSuccess)
            {
                var failureText = lastException?.Message ?? string.Empty;
                if (failureText.Contains("没有收到响应头", StringComparison.Ordinal))
                {
                    failure.ErrorType = ErrorClassifier.TimeoutHeader;
                }
                else if (lastException is TimeoutException
                    && failureText.Contains("读取响应体超过", StringComparison.Ordinal))
                {
                    failure.ErrorType = ErrorClassifier.TimeoutBody;
                }
                else if (failureText.Contains("请求超时", StringComparison.Ordinal))
                {
                    failure.ErrorType = ErrorClassifier.Timeout;
                }
            }

            // 拿不到响应时，IErrorHandlingService 只会给一个笼统的 Network：
            // 域名解析不了、端口没开、证书对不上，三种处置完全不同，挤在一个桶里等于没有信息。
            // 这里按异常链给出具体类型（.NET 8+ 的 HttpRequestError 最准，其次看内层 SocketException），
            // 只覆盖 Network 与空值，403/429/超时这些已经认领过的类型不动
            if (!failure.IsSuccess
                && (string.IsNullOrEmpty(failure.ErrorType)
                    || string.Equals(failure.ErrorType, ErrorClassifier.Network, StringComparison.OrdinalIgnoreCase)))
            {
                var transportType = ClassifyTransportFailure(lastException);
                if (transportType != null)
                {
                    failure.ErrorType = transportType;
                }
            }

            // 重定向链被拒同样是确定失败：带上 ErrorType 让引擎不打重试队列，也让浏览器兜底跳过；
            // 状态码取真实那一跳（错误处理服务会给 CrawlerException 默认填 500，等于把 302 说成服务端崩了）
            if (!failure.IsSuccess
                && lastException is RedirectChainException redirectFailure)
            {
                failure.ErrorType = "Redirect";
                if (redirectFailure.StatusCode is int redirectStatus)
                {
                    failure.StatusCode = redirectStatus;
                }
            }

            return failure;
        }

        /// <summary>
        /// 构造「按停止请求中断」的结果.
        /// </summary>
        /// <param name="request">被中断的请求.</param>
        /// <param name="lastException">中断前最后一次异常（可空）.</param>
        /// <param name="retryCount">当前重试轮次.</param>
        /// <returns>带 <see cref="DownloadResult.IsCanceled"/> 的失败结果.</returns>
        /// <remarks>
        /// <para>
        /// 单独一个方法而不是就地 new：三条中断路径（下载器退避、主判定里的策略退避、反爬分支里的策略退避）
        /// 必须给出逐字相同的结论，否则引擎的"取消不计错"只覆盖一半。
        /// </para>
        /// <para>
        /// <c>ErrorType = "Canceled"</c> 不进错误统计的 9 类：引擎看到 <see cref="DownloadResult.IsCanceled"/>
        /// 就直接跳过死信记账，这个 ErrorType 只用于日志与 trace 上认得出是谁。
        /// </para>
        /// </remarks>
        private DownloadResult BuildCanceledResult(CrawlRequest request, Exception? lastException, int retryCount)
        {
            this.logger.LogInformation(
                "退避等待被停止请求中断，{Url} 本轮不再重试（attempt {Attempt}）",
                request.Url,
                retryCount + 1);

            return new DownloadResult
            {
                Url = request.Url,
                IsSuccess = false,
                StatusCode = lastException is DownloadException { StatusCode: int canceledStatus } ? canceledStatus : 0,
                ErrorMessage = "已按停止请求中断重试",
                ErrorType = "Canceled",
                RequestId = request.RequestId,
                IsCanceled = true,
            };
        }

        /// <summary>
        /// 按异常链判断"拿不到响应"的具体原因：域名解析、连接建立、TLS 握手.
        /// </summary>
        /// <param name="exception">最后一次异常（可空）.</param>
        /// <returns><see cref="ErrorClassifier.DnsError"/> / <see cref="ErrorClassifier.ConnectError"/> / <see cref="ErrorClassifier.TlsError"/>，判不出来时 null.</returns>
        /// <remarks>
        /// 优先用 .NET 8+ 的 <see cref="HttpRequestException.HttpRequestError"/>：它由运行时归类，
        /// 比自己匹配异常类型稳定；拿不到时再看内层 <c>SocketException</c> 的 SocketError，
        /// 最后才退到文案匹配（代理层、旧路径可能只留一句中文）。
        /// 顺序上 TLS 必须排在连接之前：Windows 上握手被对端关掉时，外层是 SSL 失败、内层偏是"连接被重置"。
        /// </remarks>
        private static string? ClassifyTransportFailure(Exception? exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is HttpRequestException httpFailure)
                {
                    switch (httpFailure.HttpRequestError)
                    {
                        case HttpRequestError.NameResolutionError:
                            return ErrorClassifier.DnsError;
                        case HttpRequestError.SecureConnectionError:
                            return ErrorClassifier.TlsError;
                        case HttpRequestError.ConnectionError:
                            return ErrorClassifier.ConnectError;
                    }
                }

                if (current is System.Security.Authentication.AuthenticationException)
                {
                    return ErrorClassifier.TlsError;
                }

                if (current is System.Net.Sockets.SocketException socketFailure)
                {
                    if (socketFailure.SocketErrorCode is System.Net.Sockets.SocketError.HostNotFound
                        or System.Net.Sockets.SocketError.NoData)
                    {
                        return ErrorClassifier.DnsError;
                    }

                    if (socketFailure.SocketErrorCode is System.Net.Sockets.SocketError.ConnectionRefused
                        or System.Net.Sockets.SocketError.ConnectionReset
                        or System.Net.Sockets.SocketError.ConnectionAborted
                        or System.Net.Sockets.SocketError.HostUnreachable
                        or System.Net.Sockets.SocketError.NetworkUnreachable)
                    {
                        return ErrorClassifier.ConnectError;
                    }
                }
            }

            var text = exception?.Message;
            if (ErrorClassifier.IsDnsMessage(text))
            {
                return ErrorClassifier.DnsError;
            }

            if (ErrorClassifier.IsTlsMessage(text))
            {
                return ErrorClassifier.TlsError;
            }

            return ErrorClassifier.IsConnectMessage(text) ? ErrorClassifier.ConnectError : null;
        }

        /// <summary>
        /// 内部下载方法.
        /// </summary>
        /// <param name="request">要下载的请求.</param>
        /// <returns>下载结果.</returns>
        /// <exception cref="DownloadException">下载过程中发生的异常.</exception>
        /// <remarks>
        /// 此方法是下载过程的核心，负责实际的HTTP请求和响应处理。
        /// 它会根据配置使用代理服务器，处理重试逻辑，记录指标和异常。
        /// 使用HttpClient连接池复用和流处理以减少内存占用。.
        /// </remarks>
        private async Task<DownloadResult> DownloadInternalAsync(CrawlRequest request)
        {
            // 获取取消令牌，默认使用None
            var cancellationToken = request.CancellationToken ?? CancellationToken.None;

            // 检查取消令牌
            cancellationToken.ThrowIfCancellationRequested();

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            ProxyServer? currentProxy = null;
            HttpResponseMessage? response = null;
            int redirectHops = 0;
            string finalUrl = request.Url;

            // 创建OpenTelemetry追踪
            var tracer = TracerProvider.Default.GetTracer("CrawlerDownloader");
            using var span = tracer.StartActiveSpan("DownloadInternal", SpanKind.Client);
            span.SetAttribute("url", request.Url);
            span.SetAttribute("user_agent", this.userAgentService?.GetRandomUserAgent() ?? "default");

            // 添加请求上下文信息
            span.SetAttribute("request.id", request.RequestId ?? Guid.NewGuid().ToString());
            if (request.AdditionalHeaders != null)
            {
                foreach (var header in request.AdditionalHeaders)
                {
                    span.SetAttribute($"request.header.{header.Key}", header.Value);
                }
            }

            // 选择代理（如果启用）
            if (this.useProxies)
            {
                currentProxy = this.proxyManager?.GetNextProxy();
                if (currentProxy != null)
                {
                    this.logger.LogDebug("Using proxy for {Url}: {Proxy}", request.Url, currentProxy.Address);
                    span.SetAttribute("proxy.address", currentProxy.Address);
                    span.SetAttribute("proxy.type", currentProxy.Protocol);
                }
                else
                {
                    // 以前这里什么都不做，直接掉进下面的"无代理"分支走真实 IP：
                    // 代理全挂时既不报错也不留日志，人还以为一直在走代理——这是最坏的一种"成功"。
                    var reason = this.proxyManager == null
                        ? "代理已启用但未注入 ProxyManager"
                        : this.proxyManager.GetAvailableProxyCount() == 0
                            ? $"代理已启用但没有可用代理（共 {this.proxyManager.GetAllProxies().Count} 个，全部被禁用或列表为空）"
                            : "代理已启用但没有选中代理";

                    if (!this.allowDirectFallback)
                    {
                        if (Interlocked.Exchange(ref this.proxyExhaustedWarned, 1) == 0)
                        {
                            this.logger.LogError(
                                "{Reason}；已拒绝直连，避免把真实出口 IP 暴露出去。要放行请设 crawlerConfig:Proxy:allowDirectFallback=true",
                                reason);
                        }

                        throw new DownloadException(
                            request.Url,
                            reason + "；已拒绝直连（crawlerConfig:Proxy:allowDirectFallback=false）");
                    }

                    if (Interlocked.Exchange(ref this.directFallbackWarned, 1) == 0)
                    {
                        this.logger.LogWarning("{Reason}；按 allowDirectFallback=true 改为直连，本次运行的真实出口 IP 不再被代理隐藏", reason);
                    }
                }
            }

            HttpClient? httpClient = null;

            try
            {
                // 使用代理或直接连接
                if (currentProxy != null && this.proxyManager != null)
                {
                    // 从缓存租用一个 HttpClient，用完释放活跃标记
                    var proxyEntry = this.RentProxyClient(currentProxy);
                    httpClient = proxyEntry.Client;

                    try
                    {
                        var sent = await this.SendFollowingRedirectsAsync(httpClient, request, cancellationToken);
                        response = sent.Response;
                        redirectHops = sent.Hops;
                        finalUrl = sent.FinalUrl;
                    }
                    catch (RedirectChainException)
                    {
                        // 链本身不成立（跳数超限 / 协议不允许 / 降级）：这不是代理的错，也不必包一层
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // 记录代理失败并抛出下载异常
                        this.proxyManager.RecordFailure(currentProxy, ex.Message);
                        throw new DownloadException(request.Url, ex.Message, null, ex);
                    }
                    finally
                    {
                        proxyEntry.Release();
                    }
                }
                else
                {
                    // 使用管理的客户端（无代理情况）
                    using var managedClient = await this.httpClientManager.GetClientAsync();
                    try
                    {
                        var sent = await this.SendFollowingRedirectsAsync(managedClient.Client, request, cancellationToken);
                        response = sent.Response;
                        redirectHops = sent.Hops;
                        finalUrl = sent.FinalUrl;
                    }
                    catch (RedirectChainException)
                    {
                        // 保留异常类型：调用方靠它判断"重试也不会变"
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new DownloadException(request.Url, ex.Message, null, ex);
                    }
                }

                // 走到这里还是 3xx，只有一个原因：本轮把跟随关了（跟随开启时要么跟到终点，要么在链上抛错）。
                // 这种情况必须作为"确定失败"上报：重试同一个 302 结果不会变，浏览器兜底也没有意义。
                if (IsRedirectStatus(response.StatusCode))
                {
                    var location = response.Headers.Location?.ToString() ?? string.Empty;
                    this.logger.LogWarning(
                        "未跟随重定向（followRedirects=false）：{Url} 返回 {Status} → {Location}",
                        request.Url,
                        (int)response.StatusCode,
                        location.Length > 0 ? location : "(缺少 Location)");

                    if (currentProxy != null)
                    {
                        this.proxyManager?.RecordSuccess(currentProxy, stopwatch.Elapsed.TotalMilliseconds);
                    }

                    return new DownloadResult
                    {
                        Url = request.Url,
                        FinalUrl = finalUrl,
                        StatusCode = (int)response.StatusCode,
                        IsSuccess = false,
                        ErrorType = "Redirect",
                        ErrorMessage = location.Length > 0
                            ? $"未跟随重定向：HTTP {(int)response.StatusCode} → {location}（followRedirects=false）"
                            : $"未跟随重定向：HTTP {(int)response.StatusCode} 且响应缺少 Location（followRedirects=false）",
                        Content = string.Empty,
                        RawData = [],
                        ContentLength = 0,
                        DownloadTimeMs = stopwatch.ElapsedMilliseconds,
                        Headers = CollectResponseHeaders(response),
                    };
                }

                // 304 必须先接住：HttpResponseMessage.IsSuccessStatusCode 对 304 返回 false（它属于 3xx），
                // 落到下面的失败分支会被当成错误重试满三轮——每次"确认没变"白打三个请求。
                // 304 没有正文，所以也不进 BuildDownloadResultAsync（那里会按内容类型走文本/二进制两条路）。
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    this.logger.LogDebug("Not modified (304) for {Url}, the stored copy is still current", request.Url);

                    // 304 说明这条链路是通的：代理同样要记一次成功，否则健康巡检会把它算成"没探过"
                    if (currentProxy != null)
                    {
                        this.proxyManager?.RecordSuccess(currentProxy, stopwatch.Elapsed.TotalMilliseconds);
                    }

                    return new DownloadResult
                    {
                        Url = request.Url,
                        FinalUrl = finalUrl,
                        StatusCode = (int)HttpStatusCode.NotModified,
                        IsSuccess = true,
                        NotModified = true,
                        Content = string.Empty,
                        RawData = [],
                        ContentLength = 0,
                        ContentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty,
                        DownloadTimeMs = stopwatch.ElapsedMilliseconds,
                        Headers = CollectResponseHeaders(response),
                    };
                }

                if (!response.IsSuccessStatusCode)
                {
                    // 记录代理失败并抛出下载异常
                    if (currentProxy != null)
                    {
                        this.proxyManager?.RecordFailure(currentProxy, $"HTTP error: {response.StatusCode}");
                    }

                    throw new DownloadException(request.Url, $"HTTP error: {response.StatusCode}", (int)response.StatusCode)
                    {
                        // 响应对象马上会被 finally 释放，Retry-After 必须在这里取值带走
                        RetryAfterSeconds = ReadRetryAfterSeconds(response),
                    };
                }

                // 处理响应Cookie
                this.antiBotEvasionService?.ProcessResponseCookies(response, request.Url);

                // 记录响应信息到追踪
                span.SetAttribute("response.status_code", (int)response.StatusCode);
                span.SetAttribute("response.is_success", response.IsSuccessStatusCode);

                if (response.Content.Headers.ContentType != null)
                {
                    span.SetAttribute("response.content_type", response.Content.Headers.ContentType.ToString());
                }

                if (response.Content.Headers.ContentLength.HasValue)
                {
                    span.SetAttribute("response.content_length", response.Content.Headers.ContentLength.Value);
                }

                var result = await this.BuildDownloadResultAsync(request, response, stopwatch, cancellationToken, finalUrl);

                // 记录代理成功（带耗时，ByLatency 策略靠它排序）
                if (currentProxy != null)
                {
                    this.proxyManager?.RecordSuccess(currentProxy, stopwatch.Elapsed.TotalMilliseconds);
                }

                this.logger.LogDebug("Download successful: {Url} ({StatusCode}) in {Time}ms", request.Url, response.StatusCode, stopwatch.ElapsedMilliseconds);

                return result;
            }
            finally
            {
                response?.Dispose();
                stopwatch.Stop();
                span.SetAttribute("duration_ms", stopwatch.Elapsed.TotalMilliseconds);
                span.SetAttribute("redirect.hops", redirectHops);
                if (!string.Equals(finalUrl, request.Url, StringComparison.Ordinal))
                {
                    span.SetAttribute("redirect.final_url", finalUrl);
                }
            }
        }

        /// <summary>
        /// 创建HttpRequestMessage.
        /// </summary>
        /// <param name="request">要下载的请求.
        /// </param>
        /// <returns>创建的HttpRequestMessage.</returns>
        /// <remarks>
        /// 此方法用于创建HttpRequestMessage，设置方法、URL、User-Agent和Referrer等头信息。.
        /// </remarks>
        private HttpRequestMessage CreateHttpRequestMessage(CrawlRequest request)
            => this.CreateHttpRequestMessage(request, request.Url, isFirstHop: true, method: request.Method == CrawlMethod.GET ? HttpMethod.Get : HttpMethod.Post);

        /// <summary>
        /// 创建某一跳的 HttpRequestMessage.
        /// </summary>
        /// <param name="request">原始爬取请求（提供头、Referrer、续传信息）.</param>
        /// <param name="url">这一跳的实际地址；重定向后与 <see cref="CrawlRequest.Url"/> 不同.</param>
        /// <param name="isFirstHop">是否首跳；续传票只在首跳生效（换了资源就不能接着上次的字节拼）.</param>
        /// <param name="method">这一跳的方法；303 之类的语义转换由调用方决定.</param>
        /// <returns>新的请求消息.</returns>
        private HttpRequestMessage CreateHttpRequestMessage(CrawlRequest request, string url, bool isFirstHop, HttpMethod method)
        {
            var message = new HttpRequestMessage(method, url);

            // 断点续传：上次没下完的二进制文件，这次带 Range + If-Range 从断点继续。
            // If-Range 保证服务端文件变了就回 200 整体重下，不会把两个版本拼在一起。
            if (method == HttpMethod.Get && isFirstHop)
            {
                var ticket = this.blobStore.TryGetResumeTicket(request.Url);
                if (ticket != null)
                {
                    message.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(ticket.Offset, null);
                    var validator = ticket.ETag ?? ticket.LastModified;
                    if (!string.IsNullOrEmpty(validator))
                    {
                        message.Headers.TryAddWithoutValidation("If-Range", validator);
                    }

                    this.logger.LogDebug(
                        "Resuming {Url} from offset {Offset} (validator: {Validator})",
                        url,
                        ticket.Offset,
                        validator ?? "none");
                }
            }

            // 如果启用了反爬规避服务，使用它来配置请求
            if (this.antiBotEvasionService != null)
            {
                this.antiBotEvasionService.ConfigureRequest(message, url);
            }
            else
            {
                // 轮换User-Agent
                message.Headers.Add("User-Agent", this.userAgentService?.GetRandomUserAgent());

                // 添加Referrer
                if (!string.IsNullOrEmpty(request.Referrer))
                {
                    message.Headers.Referrer = new Uri(request.Referrer);
                }

                // 添加其他常用头信息
                message.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
                message.Headers.Add("Accept-Language", "en-US,en;q=0.5");
                message.Headers.Add("Cache-Control", "no-cache");
                message.Headers.Add("Upgrade-Insecure-Requests", "1");
            }

            // 服务端压缩：下载器已按 Content-Encoding 手动解压（gzip / deflate / br），不声明就不会触发。
            // Range 续传的二进制不能带——压缩流切不出可拼接的字节段，续传语义会失效。
            if (message.Headers.Range == null)
            {
                if (!this.EnableCompression)
                {
                    // 关压缩时覆盖而不是"不添加"：反爬服务可能刚刚加过 Accept-Encoding，
                    // 留着它就是"请求体说不要压缩、实际还在要压缩"
                    if (message.Headers.Contains("Accept-Encoding"))
                    {
                        message.Headers.Remove("Accept-Encoding");
                    }

                    message.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                }
                else if (!message.Headers.Contains("Accept-Encoding"))
                {
                    message.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");
                }
            }

            // 调用方显式给的请求头。以前这个字典只在 OpenTelemetry span 里被遍历一遍，
            // 从来没有真正加进请求——"配了、日志里能看到、抓包却没有"。
            // 优先级：受保护头（续传/定位）不可改 > 调用方的值 > 下载器内置默认值。
            if (request.AdditionalHeaders is { Count: > 0 })
            {
                foreach (var header in request.AdditionalHeaders)
                {
                    if (string.IsNullOrWhiteSpace(header.Key))
                    {
                        continue;
                    }

                    if (ProtectedRequestHeaders.Contains(header.Key))
                    {
                        this.logger.LogWarning(
                            "AdditionalHeaders 中的 {Header} 被忽略：该头由下载器管理（续传/主机定位），覆盖会破坏请求语义",
                            header.Key);
                        continue;
                    }

                    if (message.Headers.Contains(header.Key))
                    {
                        // 显式配置覆盖内置默认值，而不是追加成多值（多值会让 Accept-Encoding 之类变成 "gzip, gzip"）
                        message.Headers.Remove(header.Key);
                    }

                    if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    {
                        this.logger.LogWarning(
                            "AdditionalHeaders 中的 {Header} 未能加入请求（请求侧不允许该头，或值不合法）",
                            header.Key);
                    }
                }
            }

            return message;
        }

        /// <summary>
        /// 收集响应头（含内容头）.
        /// </summary>
        /// <param name="response">HTTP 响应.</param>
        /// <returns>头字典（大小写不敏感）.</returns>
        /// <remarks>
        /// <c>Last-Modified</c> / <c>Content-Type</c> / <c>Content-Length</c> 挂在 <c>response.Content.Headers</c> 上，
        /// 只读 <c>response.Headers</c> 会漏掉它们——而 <c>Last-Modified</c> 正是条件请求的两个校验器之一。
        /// </remarks>
        private static Dictionary<string, string> CollectResponseHeaders(HttpResponseMessage response)
        {
            var headers = response.Headers.ToDictionary(
                h => h.Key,
                h => string.Join(",", h.Value),
                StringComparer.OrdinalIgnoreCase);

            if (response.Content != null)
            {
                foreach (var header in response.Content.Headers)
                {
                    headers[header.Key] = string.Join(",", header.Value);
                }
            }

            return headers;
        }

        /// <summary>
        /// 读取响应里的 <c>Retry-After</c>，折成秒数.
        /// </summary>
        /// <param name="response">HTTP 响应.</param>
        /// <returns>站点要求的等待秒数；没有该头或解析失败返回 null.</returns>
        /// <remarks>
        /// 不用 <c>response.Headers.RetryAfter</c> 那个强类型属性：它对两种形式都做了转换，
        /// 但拿不到"原值到底是什么"，而这里的解析规则（小数秒、已过期怎么办、非法值忽略）
        /// 需要一个能单独跑单测的入口。
        /// </remarks>
        private static double? ReadRetryAfterSeconds(HttpResponseMessage response)
        {
            if (!response.Headers.TryGetValues("Retry-After", out var values))
            {
                return null;
            }

            foreach (var value in values)
            {
                if (RetryAfterHeader.TryParse(value, out var seconds))
                {
                    return seconds;
                }
            }

            return null;
        }

        /// <summary>
        /// 下载器自己管理、不允许被 <see cref="CrawlRequest.AdditionalHeaders"/> 覆盖的请求头.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>Range</c> / <c>If-Range</c>：续传语义。用户随手配一个会把"从断点追加"变成"从偏移 0 追加"，
        /// 拼出来的文件看着完整、内容错位，比直接失败难发现得多。
        /// </para>
        /// <para>
        /// <c>Host</c>：连的是 A 站点、报的是 B 的主机名，等于让目标服务端把请求路由到另一个虚拟主机——
        /// 这类"看着通、其实打错站"的配置一律不接受。
        /// </para>
        /// </remarks>
        private static readonly HashSet<string> ProtectedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Range",
            "If-Range",
            "Host",
        };

        /// <summary>
        /// 根据响应内容构造下载结果：文本类读进内存并受上限约束，二进制类流式落盘（支持断点续传）。
        /// </summary>
        /// <param name="request">当前请求。</param>
        /// <param name="response">HTTP 响应。</param>
        /// <param name="stopwatch">计时器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <param name="finalUrl">跟随重定向后实际落地的地址（无重定向时等于 request.Url）。</param>
        /// <returns>下载结果。</returns>
        private async Task<DownloadResult> BuildDownloadResultAsync(
            CrawlRequest request,
            HttpResponseMessage response,
            System.Diagnostics.Stopwatch stopwatch,
            CancellationToken cancellationToken,
            string finalUrl)
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            var isTextual = ContentBlobStore.IsTextual(mediaType);
            var maxFileBytes = this.MaxFileBytes > 0 ? this.MaxFileBytes : long.MaxValue;

            // 压缩方式记一行：文本被存成乱码时，第一现场就是这里（曾出现"Content-Encoding 未覆盖 → 压缩流当正文入库"）
            var encodings = response.Content.Headers.ContentEncoding;
            if (encodings.Count > 0)
            {
                this.logger.LogDebug(
                    "Response {Url} declared Content-Encoding: {Encodings}",
                    request.Url,
                    string.Join(", ", encodings));
            }

            // 二进制：服务端报了 Content-Length 且超过单文件上限，就地失败，不必先下几十兆再丢。
            // 文本类不走这条路——它的策略是截断（IsTruncated），不是拒收。
            var declaredLength = response.Content.Headers.ContentLength;
            if (!isTextual && declaredLength.HasValue && declaredLength.Value > maxFileBytes)
            {
                this.blobStore.DiscardPartial(request.Url);
                throw new DownloadException(
                    request.Url,
                    $"文件大小 {declaredLength.Value} 字节超过单文件上限 {maxFileBytes} 字节",
                    413);
            }

            DownloadResult result;
            if (!isTextual)
            {
                // 二进制（图片/PDF/压缩包等）：不经过内存，直接流式落盘，支持 Range 续传
                var blob = await this.DownloadBinaryToBlobAsync(request, response, mediaType, cancellationToken);
                result = new DownloadResult
                {
                    Url = request.Url,
                    FinalUrl = finalUrl,
                    Content = string.Empty,
                    RawData = [],
                    ContentFile = blob.RelativePath,
                    ContentSha256 = blob.Sha256,
                    ContentLength = blob.Length,
                };
            }
            else
            {
                // 文本类的可读上限同时受"正文上限"和"单文件上限"约束，取更小的那个
                var textLimit = Math.Min(this.MaxContentBytes <= 0 ? long.MaxValue : this.MaxContentBytes, maxFileBytes);
                var (bytes, truncated) = await this.ReadBodyBytesAsync(response, textLimit, cancellationToken);
                var content = await this.DecodeBodyAsync(bytes, response);

                var rawData = this.IncludeRawData ? bytes : [];
                var contentFile = string.Empty;

                // 内容指纹与"存不存原始字节"解耦：字节已经在内存里，算一次哈希的开销
                // （8MB 上限下约 10-30ms）远小于一次请求，换来的是"这条记录的内容有没有变"
                // 可判断。落 blobs 时复用同一份字节，哈希值必然与 ContentFile 一致。
                // 注意：截断页算的是截断后的字节，它是"这条记录"的指纹，不是远端资源的指纹。
                var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

                // 不需要原始字节时就不落盘：正文已经在 Content 里，再写一份 block 只是把同一段
                // 文本存两遍（Content 字符串 + blobs 文件），并不省下任何信息
                if (this.IncludeRawData && bytes.Length > this.MaxInlineBytes)
                {
                    // 中等体积文本：正文仍交给解析器，但字节落盘，库里只存路径
                    var blob = await this.blobStore.WriteAsync(bytes, mediaType, cancellationToken);
                    contentFile = blob.RelativePath;
                    rawData = [];
                }

                result = new DownloadResult
                {
                    Url = request.Url,
                    FinalUrl = finalUrl,
                    Content = content,
                    RawData = rawData,
                    ContentFile = contentFile,
                    ContentSha256 = sha256,
                    ContentLength = bytes.Length,
                    IsTruncated = truncated,
                };

                if (truncated)
                {
                    this.logger.LogWarning(
                        "Response body of {Url} exceeded MaxContentBytes ({Max} bytes), truncated at {Actual} bytes",
                        request.Url,
                        this.MaxContentBytes,
                        bytes.Length);
                }
            }

            result.ContentType = mediaType;
            result.StatusCode = (int)response.StatusCode;
            result.DownloadTimeMs = stopwatch.ElapsedMilliseconds;
            result.Headers = CollectResponseHeaders(response);
            result.IsSuccess = true;
            return result;
        }

        /// <summary>
        /// 把响应体流式写入 blobs，带 Range 续传。
        /// </summary>
        /// <param name="request">当前请求。</param>
        /// <param name="response">HTTP 响应。</param>
        /// <param name="mediaType">媒体类型。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>内容块描述。</returns>
        private async Task<BlobInfo> DownloadBinaryToBlobAsync(
            CrawlRequest request,
            HttpResponseMessage response,
            string mediaType,
            CancellationToken cancellationToken)
        {
            // 压缩过的二进制既不能按偏移续传（字节边界对不上），也不能直接落盘（存下来是压缩流）
            var encoded = response.Content.Headers.ContentEncoding.Count > 0;
            var ticket = encoded ? null : this.blobStore.TryGetResumeTicket(request.Url);

            // 只有 206 且服务端从我们期望的位置开始，才允许追加；否则整体重写
            var append = false;
            if (ticket != null && response.StatusCode == System.Net.HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                append = range?.From == ticket.Offset;
                if (!append)
                {
                    this.logger.LogWarning(
                        "Server returned 206 from {From} but local partial starts at {Offset}, restarting {Url}",
                        range?.From,
                        ticket.Offset,
                        request.Url);
                }
            }

            var partPath = this.blobStore.GetPartialFilePath(request.Url);
            if (!append)
            {
                // 整体重写：清掉旧分片（长度可能比新文件还大）
                using (new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                }
            }

            var maxFileBytes = this.MaxFileBytes > 0 ? this.MaxFileBytes : long.MaxValue;
            var alreadyOnDisk = append ? new FileInfo(partPath).Length : 0;
            if (alreadyOnDisk > maxFileBytes)
            {
                this.blobStore.DiscardPartial(request.Url);
                throw new DownloadException(
                    request.Url,
                    $"已下分片 {alreadyOnDisk} 字节超过单文件上限 {maxFileBytes} 字节",
                    413);
            }

            // 先记 ETag/Last-Modified：即使这次中途断了，下次重试也能带 If-Range 强校验
            this.blobStore.SaveResumeMetadata(
                request.Url,
                response.Headers.ETag?.Tag,
                response.Content.Headers.LastModified?.ToString("R"),
                response.Content.Headers.ContentRange?.Length);

            try
            {
                await using var raw = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var source = GetContentStream(response, raw);
                await using var target = new FileStream(partPath, FileMode.Append, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    int read;
                    var written = alreadyOnDisk;
                    while ((read = await this.ReadWithIdleTimeoutAsync(source, buffer, cancellationToken)) > 0)
                    {
                        written += read;
                        if (written > maxFileBytes)
                        {
                            // 没有 Content-Length 的流式响应只能边写边数：一旦越界，分片必须立刻丢掉，
                            // 否则下次续传还会从同一个超限位置继续，永远失败
                            this.blobStore.DiscardPartial(request.Url);
                            throw new DownloadException(
                                request.Url,
                                $"下载已超过单文件上限 {maxFileBytes} 字节，已中止并丢弃分片",
                                413);
                        }

                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or TimeoutException)
            {
                // 保留 .part，交给下一次重试续传
                var kept = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                this.logger.LogWarning(
                    ex,
                    "Binary download of {Url} interrupted at {Bytes} bytes, partial kept for resume",
                    request.Url,
                    kept);
                throw;
            }

            var info = await this.blobStore.CommitPartialAsync(request.Url, mediaType, cancellationToken);
            this.logger.LogDebug(
                "Binary download of {Url} stored as {Path} ({Bytes} bytes, sha256 {Hash}, resumed: {Resumed})",
                request.Url,
                info.RelativePath,
                info.Length,
                info.Sha256,
                append);
            return info;
        }

        /// <summary>
        /// 有上限地读取响应体：最多读 maxBytes，超出的部分不再读，只记一个截断标记。
        /// </summary>
        /// <param name="response">HTTP 响应。</param>
        /// <param name="maxBytes">字节上限。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已读取的字节与是否被截断。</returns>
        private async Task<(byte[] Bytes, bool Truncated)> ReadBodyBytesAsync(
            HttpResponseMessage response,
            long maxBytes,
            CancellationToken cancellationToken)
        {
            var limit = maxBytes <= 0 ? long.MaxValue : maxBytes;
            using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var contentStream = GetContentStream(response, responseStream);
            using var buffer = new MemoryStream();

            var chunk = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long total = 0;
                while (total < limit)
                {
                    var want = (int)Math.Min(chunk.Length, limit - total);
                    var read = await this.ReadWithIdleTimeoutAsync(contentStream, chunk.AsMemory(0, want), cancellationToken);
                    if (read <= 0)
                    {
                        return (buffer.ToArray(), false);
                    }

                    buffer.Write(chunk, 0, read);
                    total += read;
                }

                // 刚好读满上限：再探一个字节，确认到底是"刚好等于上限"还是"还没读完"
                var probe = await this.ReadWithIdleTimeoutAsync(contentStream, chunk.AsMemory(0, 1), cancellationToken);
                return (buffer.ToArray(), probe > 0);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }

        /// <summary>
        /// 判断状态码是否属于"需要跟随"的重定向.
        /// </summary>
        /// <param name="statusCode">HTTP 状态码.</param>
        /// <returns>true 表示 301/302/303/307/308.</returns>
        private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
            statusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect;

        /// <summary>
        /// 计算下一跳该用的方法.
        /// </summary>
        /// <param name="method">当前跳的方法.</param>
        /// <param name="statusCode">当前跳的状态码.</param>
        /// <returns>下一跳的方法.</returns>
        /// <remarks>
        /// 301/302 的"POST 改 GET"是浏览器的既成事实（RFC 允许但历史上都这么干），303 是规范要求；
        /// 307/308 明确要求保持方法，所以只在 301/302/303 上降级。
        /// </remarks>
        private static HttpMethod MethodAfterRedirect(HttpMethod method, HttpStatusCode statusCode)
        {
            if (method != HttpMethod.Post)
            {
                return method;
            }

            return statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                ? HttpMethod.Get
                : method;
        }

        /// <summary>
        /// 发送请求并在下载器内部跟随 3xx（跳数上限 <see cref="EffectiveMaxRedirects"/>，默认 5）.
        /// </summary>
        /// <param name="client">HttpClient.</param>
        /// <param name="request">原始爬取请求.</param>
        /// <param name="cancellationToken">调用方取消令牌.</param>
        /// <returns>最后一跳的响应；跟随关闭时返回首个 3xx 响应.</returns>
        /// <remarks>
        /// <para>
        /// 以前这里靠 <c>HttpClientHandler.AllowAutoRedirect</c>：跳数不可见、不记日志、相对地址由框架解析，
        /// 请求体里的 <c>followRedirects</c> 更是没有任何消费点。改成自己跟之后，
        /// 跳数、每一跳的主机变化、以及"https 被降级成 http"都能看见并拦住。
        /// </para>
        /// <para>
        /// 预算是**整条链**的：<see cref="RequestTimeout"/> 只建一个 deadline，
        /// 否则"2 秒超时"会被 N 跳放大成 N×2 秒。
        /// </para>
        /// </remarks>
        private async Task<RedirectSendResult> SendFollowingRedirectsAsync(
            HttpClient client,
            CrawlRequest request,
            CancellationToken cancellationToken)
        {
            int redirectHops = 0;
            var finalUrl = request.Url;

            var budget = this.requestTimeout;
            using var deadline = budget > TimeSpan.Zero
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            deadline?.CancelAfter(budget);
            var token = deadline?.Token ?? cancellationToken;

            var currentUrl = request.Url;
            var method = request.Method == CrawlMethod.GET ? HttpMethod.Get : HttpMethod.Post;

            while (true)
            {
                HttpResponseMessage response;
                using (var message = this.CreateHttpRequestMessage(request, currentUrl, isFirstHop: redirectHops == 0, method))
                {
                    try
                    {
                        response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget > TimeSpan.Zero)
                    {
                        throw new DownloadException(
                            currentUrl,
                            $"请求超时：{budget.TotalSeconds:0.##}s 内没有收到响应头（本轮 timeoutSeconds；"
                            + "客户端自身的 timeout 仍会兜底，两者先到点的生效）");
                    }
                }

                if (!this.followRedirects || !IsRedirectStatus(response.StatusCode))
                {
                    return new RedirectSendResult(response, redirectHops, finalUrl);
                }

                if (redirectHops >= this.EffectiveMaxRedirects)
                {
                    var loopStatus = (int)response.StatusCode;
                    response.Dispose();
                    throw new RedirectChainException(
                        currentUrl,
                        $"重定向次数超过 {this.EffectiveMaxRedirects} 次（本次链：{DescribeChain(request.Url, currentUrl, redirectHops)}）；"
                        + "疑似重定向环，放任下去只会把同一份流量打满一轮又一轮",
                        loopStatus);
                }

                var location = response.Headers.Location;
                if (location == null)
                {
                    var statusWithoutLocation = (int)response.StatusCode;
                    response.Dispose();
                    throw new RedirectChainException(
                        currentUrl,
                        $"HTTP {statusWithoutLocation} 重定向但响应缺少 Location，无法继续",
                        statusWithoutLocation);
                }

                Uri next;
                try
                {
                    // 相对 Location 必须按"当前这一跳"的地址解析，不是按最初的 request.Url：
                    // A → B → "../c" 里那个相对路径是相对 B 的
                    var baseUri = new Uri(currentUrl, UriKind.Absolute);
                    next = location.IsAbsoluteUri ? location : new Uri(baseUri, location);
                }
                catch (UriFormatException ex)
                {
                    response.Dispose();
                    throw new RedirectChainException(currentUrl, $"重定向 Location 无法解析：{location}（{ex.Message}）", null, ex);
                }

                // 只允许 http/https：file:// 之类一旦被跟进来，等于把本地文件读进抓取结果
                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                {
                    var schemeStatus = (int)response.StatusCode;
                    response.Dispose();
                    throw new RedirectChainException(
                        currentUrl,
                        $"重定向目标协议不被允许：{next.Scheme}://（只允许 http/https）→ {next}",
                        schemeStatus);
                }

                // https → http 是明文降级：内容可能在链路上被改写，抓到的正文不能当可信原件
                if (IsHttpsToHttpDowngrade(currentUrl, next.AbsoluteUri))
                {
                    var downgradeStatus = (int)response.StatusCode;
                    response.Dispose();
                    throw new RedirectChainException(
                        currentUrl,
                        $"拒绝重定向降级：https → http（{currentUrl} → {next}）。要放行请直接用 http 起始地址",
                        downgradeStatus);
                }

                var statusCode = (int)response.StatusCode;
                var nextMethod = MethodAfterRedirect(method, response.StatusCode);

                if (!string.Equals(new Uri(currentUrl).Host, next.Host, StringComparison.OrdinalIgnoreCase))
                {
                    // 跨主机 = "这次抓取实际落在了另一个站上"：以前只记一条日志就继续发，
                    // 于是 allowedDomains 拦得住"爬出站外的新链接"，拦不住"站内页 302 到站外"。
                    // 现在策略决定放不放行，默认仍是照跟（只记日志）
                    var rejection = this.DescribeCrossHostRejection(currentUrl, next, statusCode, redirectHops + 1);
                    if (rejection != null)
                    {
                        response.Dispose();
                        throw new RedirectChainException(currentUrl, rejection, statusCode);
                    }

                    this.logger.LogInformation(
                        "重定向跨主机：{FromHost} → {ToHost}（第 {Hop} 跳，{Status}，策略 {Policy}）",
                        new Uri(currentUrl).Host,
                        next.Host,
                        redirectHops + 1,
                        statusCode,
                        CrossHostRedirectPolicies.ToText(this.runCrossHostRedirectPolicy));
                }
                else
                {
                    this.logger.LogDebug(
                        "重定向跟随：{From} → {To}（第 {Hop} 跳，{Status}）",
                        currentUrl,
                        next,
                        redirectHops + 1,
                        statusCode);
                }

                if (nextMethod != method)
                {
                    this.logger.LogInformation(
                        "重定向改变方法：{From} → {To}（HTTP {Status}）",
                        method,
                        nextMethod,
                        statusCode);
                    method = nextMethod;
                }

                response.Dispose();
                redirectHops++;
                currentUrl = next.AbsoluteUri;
                finalUrl = currentUrl;
            }
        }

        /// <summary>
        /// 把重定向链描述成一段可读文本，用于失败信息.
        /// </summary>
        /// <param name="startUrl">起始地址.</param>
        /// <param name="lastUrl">最后一跳地址.</param>
        /// <param name="hops">已跟随跳数.</param>
        /// <returns>链描述.</returns>
        private static string DescribeChain(string startUrl, string lastUrl, int hops)
        {
            if (hops == 0)
            {
                return startUrl;
            }

            return hops == 1 ? $"{startUrl} → {lastUrl}" : $"{startUrl} → …（{hops} 跳）→ {lastUrl}";
        }

        /// <summary>
        /// 判断这次重定向是不是 https → http 的明文降级.
        /// </summary>
        /// <param name="fromUrl">当前这一跳的地址.</param>
        /// <param name="toUrl">重定向目标地址.</param>
        /// <returns>true 表示是降级.</returns>
        /// <remarks>
        /// 单独抽出来是为了能直接钉住判据：真实 https 站点的降级重定向在本地假站上造不出来
        /// （起 TLS 服务要证书，而下载器的 handler 不接外部信任链）。
        /// </remarks>
        internal static bool IsHttpsToHttpDowngrade(string fromUrl, string toUrl)
        {
            if (!Uri.TryCreate(fromUrl, UriKind.Absolute, out var from)
                || !Uri.TryCreate(toUrl, UriKind.Absolute, out var to))
            {
                return false;
            }

            return string.Equals(from.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && string.Equals(to.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 把请求体里的超时收敛到 [1s, 300s].
        /// </summary>
        /// <param name="value">原始值.</param>
        /// <returns>收敛后的值.</returns>
        private TimeSpan ClampRequestTimeout(TimeSpan value)
        {
            if (value < TimeSpan.FromSeconds(1))
            {
                return TimeSpan.FromSeconds(1);
            }

            return value > TimeSpan.FromSeconds(300) ? TimeSpan.FromSeconds(300) : value;
        }

        /// <summary>
        /// 带空闲超时的流读取：每读一次最多等 <see cref="Timeout"/>，超时抛 <see cref="TimeoutException"/>.
        /// </summary>
        /// <param name="stream">响应流.</param>
        /// <param name="buffer">缓冲区.</param>
        /// <param name="cancellationToken">调用方取消令牌.</param>
        /// <returns>读到的字节数，0 表示流结束.</returns>
        /// <remarks>
        /// HttpClient 在 ResponseHeadersRead 模式下只保证"响应头"受 Timeout 约束，正文读多久没有上限；
        /// 服务端发一半卡住时，原来会一直占着 worker 和并发名额，这里是补上那段缺失的超时。
        /// </remarks>
        private async ValueTask<int> ReadWithIdleTimeoutAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var timeout = this.Timeout;
            if (timeout <= TimeSpan.Zero || timeout == System.Threading.Timeout.InfiniteTimeSpan)
            {
                return await stream.ReadAsync(buffer, cancellationToken);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                return await stream.ReadAsync(buffer, cts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"读取响应体超过 {timeout.TotalSeconds:F0}s 没有收到数据");
            }
        }

        /// <summary>
        /// 按响应声明的编码把字节解码成字符串。
        /// </summary>
        /// <param name="bytes">响应体字节。</param>
        /// <param name="response">HTTP 响应。</param>
        /// <returns>解码后的字符串。</returns>
        private async Task<string> DecodeBodyAsync(byte[] bytes, HttpResponseMessage response)
        {
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            using var stream = new MemoryStream(bytes, writable: false);
            var encoding = await this.DetectEncodingAsync(stream, response);
            stream.Position = 0;
            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync();
        }

        /// <summary>
        /// 检测HTTP响应内容的编码（异步流版本）.
        /// </summary>
        /// <param name="stream">HTTP响应内容的流.
        /// </param>
        /// <param name="response">HTTP响应消息.
        /// </param>
        /// <returns>检测到的编码.</returns>
        /// <remarks>
        /// 此方法用于检测HTTP响应内容的编码，包括从HTTP头和HTML meta标签中提取编码。
        /// 从流中读取少量数据进行检测，然后重置流位置。
        /// 如果无法检测到编码，则返回UTF-8编码。.
        /// </remarks>
        private async Task<Encoding> DetectEncodingAsync(Stream stream, HttpResponseMessage response)
        {
            // 从HTTP头获取编码
            var charset = response.Content.Headers.ContentType?.CharSet;
            if (!string.IsNullOrEmpty(charset))
            {
                try
                {
                    return Encoding.GetEncoding(charset);
                }
                catch
                {
                    this.logger.LogDebug("Unsupported charset: {Charset}", charset);
                }
            }

            // 从HTML meta标签检测编码
            try
            {
                // 保存当前流位置
                var originalPosition = stream.Position;

                // 读取前8KB用于编码检测
                var buffer = new byte[Math.Min(8192, (int)stream.Length)];
                var bytesRead = await stream.ReadAsync(buffer);

                // 重置流位置
                stream.Seek(originalPosition, SeekOrigin.Begin);

                if (bytesRead > 0)
                {
                    // 创建实际读取的字节的副本
                    var contentBytes = buffer;
                    if (bytesRead < buffer.Length)
                    {
                        Array.Resize(ref contentBytes, bytesRead);
                    }

                    var encoding = EncodingDetector.DetectFromContent(contentBytes);
                    if (encoding != null)
                    {
                        return encoding;
                    }
                }
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Failed to detect encoding from content");
            }

            return Encoding.UTF8;
        }

        /// <summary>
        /// 检测HTTP响应内容的编码（字节数组版本，用于向后兼容）.
        /// </summary>
        /// <param name="content">HTTP响应内容的字节数组.
        /// </param>
        /// <param name="response">HTTP响应消息.
        /// </param>
        /// <returns>检测到的编码.</returns>
        private Encoding DetectEncoding(byte[] content, HttpResponseMessage response)
        {
            // 从HTTP头获取编码
            var charset = response.Content.Headers.ContentType?.CharSet;
            if (!string.IsNullOrEmpty(charset))
            {
                try
                {
                    return Encoding.GetEncoding(charset);
                }
                catch
                {
                    this.logger.LogDebug("Unsupported charset: {Charset}", charset);
                }
            }

            // 从HTML meta标签检测编码
            try
            {
                var encoding = EncodingDetector.DetectFromContent(content);
                if (encoding != null)
                {
                    return encoding;
                }
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Failed to detect encoding from content");
            }

            return Encoding.UTF8;
        }

        /// <summary>
        /// 跟随重定向之后的结果：最终响应 + 跳数 + 最后一跳地址.
        /// </summary>
        /// <remarks>
        /// 异步方法不能带 <c>out</c> 参数，所以用一个小结构把这三个值一起带回；
        /// 跳数与最终地址要进日志和 OpenTelemetry，光返回 <see cref="HttpResponseMessage"/> 就丢了。
        /// </remarks>
        /// <param name="Response">最终响应（跟随关闭时是首个 3xx）.</param>
        /// <param name="Hops">实际跟随的跳数.</param>
        /// <param name="FinalUrl">最后一跳的地址.</param>
        private readonly record struct RedirectSendResult(HttpResponseMessage Response, int Hops, string FinalUrl);

        /// <summary>
        /// 单个代理的 HttpClient 缓存项，记录活跃使用数便于淘汰时跳过正在用的连接.
        /// </summary>
        private sealed class ProxyClientEntry : IDisposable
        {
            private readonly HttpClientHandler handler;
            private long lastUsedTicks;
            private int activeUsers;
            private int disposed;

            /// <summary>
            /// 初始化 <see cref="ProxyClientEntry"/> 类的新实例.
            /// </summary>
            /// <param name="address">代理地址.</param>
            /// <param name="client">该代理对应的 HttpClient.</param>
            /// <param name="handler">底层处理器.</param>
            public ProxyClientEntry(string address, HttpClient client, HttpClientHandler handler)
            {
                this.Address = address;
                this.Client = client;
                this.handler = handler;
                this.lastUsedTicks = Environment.TickCount64;
            }

            /// <summary>
            /// Gets 代理地址.
            /// </summary>
            public string Address { get; }

            /// <summary>
            /// Gets 该代理对应的 HttpClient.
            /// </summary>
            public HttpClient Client { get; }

            /// <summary>
            /// Gets 当前正在使用该连接的请求数.
            /// </summary>
            public int ActiveUsers => Volatile.Read(ref this.activeUsers);

            /// <summary>
            /// Gets 最近一次使用的时间戳（毫秒）.
            /// </summary>
            public long LastUsedTicks => Volatile.Read(ref this.lastUsedTicks);

            /// <summary>
            /// 标记开始使用，并刷新最近使用时间.
            /// </summary>
            public void Rent()
            {
                Interlocked.Increment(ref this.activeUsers);
                Volatile.Write(ref this.lastUsedTicks, Environment.TickCount64);
            }

            /// <summary>
            /// 标记使用结束.
            /// </summary>
            public void Release()
            {
                Interlocked.Decrement(ref this.activeUsers);
                Volatile.Write(ref this.lastUsedTicks, Environment.TickCount64);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref this.disposed, 1) == 1)
                {
                    return;
                }

                this.Client.Dispose();
                this.handler.Dispose();
            }
        }
    }
}