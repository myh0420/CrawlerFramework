// CrawlerDownloader.Headless/HeadlessFallbackDownloader.cs
using CrawlerFramework.CrawlerEntity.Diagnostics;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrawlerFramework.CrawlerDownloader.Headless;

/// <summary>
/// 直连优先、浏览器兜底的下载器装饰器。
/// </summary>
/// <remarks>
/// <para>先走 <see cref="primary"/>（通常是 AdvancedDownloader），再用 <see cref="HeadlessRenderPolicy"/> 判断内容是否为 JS 渲染壳；
/// 判定为壳时才调用 <see cref="fallback"/>（通常是 <see cref="HeadlessDownloader"/>）。</para>
/// <para>之所以用装饰器而不是纯插件：引擎的插件链优先于默认下载器，若直接把浏览器下载器注册为插件，会变成"浏览器优先"，
/// 与本意相反。把它注册为容器中的 IDownloader 即可得到 HTTP 优先的顺序。</para>
/// </remarks>
public class HeadlessFallbackDownloader : IDownloader, IRobotsPolicySink, IRequestTimeoutSink, IFollowRedirectSink, IProxyConfigSink, IHeadlessRenderSink, IDownloadPolicySink, IRetryPolicySink, IRedirectPolicySink, IAntiBotDetectionSink
{
    /// <summary>
    /// 主下载器（直连）。
    /// </summary>
    private readonly IDownloader primary;

    /// <summary>
    /// 兜底下载器（浏览器渲染）。
    /// </summary>
    private readonly IDownloader fallback;

    /// <summary>
    /// 本轮是否允许渲染；null 表示请求体没表态。
    /// </summary>
    private bool? javascriptEnabled;

    /// <summary>
    /// 本轮渲染墙钟上限（秒）；小于等于 0 表示用配置值。
    /// </summary>
    private int javascriptTimeoutSeconds;

    /// <summary>
    /// 日志记录器。
    /// </summary>
    private readonly ILogger<HeadlessFallbackDownloader> logger;

    /// <summary>
    /// 判定为"几乎没有可见文字"的阈值。
    /// </summary>
    private int minVisibleTextLength;

    /// <summary>
    /// 连续超时次数；成功一次即归零.
    /// </summary>
    private int consecutiveTimeouts;

    /// <summary>
    /// 隔离截止时间；此前不再调用浏览器兜底.
    /// </summary>
    private DateTimeOffset quarantinedUntil = DateTimeOffset.MinValue;

    /// <summary>
    /// Gets or sets a value indicating whether 请求前是否按 robots.txt 校验.
    /// </summary>
    /// <remarks>
    /// 透传给被包装的主下载器：引擎拿到的是这层壳，开关必须继续往里传，
    /// 否则"关闭 robots"会停在壳这一层。
    /// </remarks>
    public bool RespectRobotsTxt
    {
        get => this.primary is IRobotsPolicySink sink && sink.RespectRobotsTxt;
        set
        {
            if (this.primary is IRobotsPolicySink sink)
            {
                sink.RespectRobotsTxt = value;
            }
        }
    }

    /// <summary>
    /// Gets or sets 本轮请求的响应头等待上限.
    /// </summary>
    /// <remarks>
    /// 和 <see cref="RespectRobotsTxt"/> 同一个道理：引擎注入的 IDownloader 是这层壳，
    /// 超时预算必须继续往里传给它包装的下载器，否则请求体里的 timeoutSeconds 只改到壳上，
    /// 真正发请求的那个下载器一无所知（浏览器兜底那条路同样要收紧，不然 2 秒的预算会被渲染进程放大成几十秒）。
    /// </remarks>
    public TimeSpan RequestTimeout
    {
        get => this.primary is IRequestTimeoutSink sink ? sink.RequestTimeout : TimeSpan.Zero;
        set
        {
            if (this.primary is IRequestTimeoutSink primarySink)
            {
                primarySink.RequestTimeout = value;
            }

            if (this.fallback is IRequestTimeoutSink fallbackSink)
            {
                fallbackSink.RequestTimeout = value;
            }
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether 本轮是否跟随重定向.
    /// </summary>
    /// <remarks>
    /// 同 <see cref="RequestTimeout"/>：透传给被包装的下载器。跟随逻辑在下载器里，
    /// 壳这一层不自己拼请求，所以只转发、不判断。
    /// </remarks>
    public bool FollowRedirects
    {
        get => this.primary is IFollowRedirectSink sink && sink.FollowRedirects;
        set
        {
            if (this.primary is IFollowRedirectSink primarySink)
            {
                primarySink.FollowRedirects = value;
            }

            if (this.fallback is IFollowRedirectSink fallbackSink)
            {
                fallbackSink.FollowRedirects = value;
            }
        }
    }

    /// <summary>
    /// 应用本轮下载策略（是否保留原始字节、是否声明压缩）.
    /// </summary>
    /// <param name="options">本轮策略.</param>
    /// <remarks>
    /// 同 <see cref="ApplyProxyConfig"/>：这一层不发请求，只往下转。
    /// 两个开关分别影响"存不存原始字节"和"请求头怎么写"，任一漏转都会让请求体的设置停在壳这一层。
    /// 浏览器渲染那条路径（fallback）没有 Accept-Encoding 的概念，但 RawData 它有：
    /// <c>HeadlessOptions.IncludeRawData</c> 决定渲染结果带不带原始字节，所以两个都要转。
    /// </remarks>
    public void ApplyDownloadPolicy(RunDownloadPolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (this.primary is IDownloadPolicySink primarySink)
        {
            primarySink.ApplyDownloadPolicy(options);
        }

        if (this.fallback is IDownloadPolicySink fallbackSink)
        {
            fallbackSink.ApplyDownloadPolicy(options);
        }
    }

    /// <summary>
    /// 应用本轮重试设置.
    /// </summary>
    /// <param name="options">本轮设置.</param>
    /// <remarks>
    /// 重试循环在真正发请求的主下载器里；这一层只转发。浏览器兜底那条路径没有自己的重试循环，
    /// 但它包在主下载器外侧的调用链上，漏转会让"这一轮别重试"停在壳这一层。
    /// </remarks>
    public void ApplyRetryPolicy(RunRetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (this.primary is IRetryPolicySink primarySink)
        {
            primarySink.ApplyRetryPolicy(options);
        }

        if (this.fallback is IRetryPolicySink fallbackSink)
        {
            fallbackSink.ApplyRetryPolicy(options);
        }
    }

    /// <summary>
    /// 应用本轮反爬检测设置.
    /// </summary>
    /// <param name="options">本轮设置.</param>
    /// <remarks>
    /// 只转发。检测在真正抓取的那一层（以及兜底渲染那一层）里跑，壳这一层不重复判 ——
    /// 上一项（第 67 项）就是因为壳漏实现 sink 接口，引擎的 <c>is</c> 判断不成立，整块设置被静默跳过。
    /// </remarks>
    public void ApplyAntiBotDetection(RunAntiBotOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (this.primary is IAntiBotDetectionSink primarySink)
        {
            primarySink.ApplyAntiBotDetection(options);
        }

        if (this.fallback is IAntiBotDetectionSink fallbackSink)
        {
            fallbackSink.ApplyAntiBotDetection(options);
        }
    }

    /// <summary>
    /// 应用本轮重定向策略（跨主机要不要跟、跳数上限）.
    /// </summary>
    /// <param name="options">本轮策略.</param>
    /// <remarks>
    /// 同 <see cref="ApplyRetryPolicy"/>：只转发，判在真正跟跳转的那一层。
    /// 这里漏实现的话，引擎的 <c>is IRedirectPolicySink</c> 直接不成立 —— 整块策略被静默跳过，
    /// 日志里连一行都不会留（本项 E2E 第一次跑就是这么发现的：站点照样被跨主机打到）。
    /// </remarks>
    public void ApplyRedirectPolicy(RunRedirectOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (this.primary is IRedirectPolicySink primarySink)
        {
            primarySink.ApplyRedirectPolicy(options);
        }

        if (this.fallback is IRedirectPolicySink fallbackSink)
        {
            fallbackSink.ApplyRedirectPolicy(options);
        }
    }

    /// <summary>
    /// 应用本轮代理设置.
    /// </summary>
    /// <param name="options">本轮设置.</param>
    /// <returns>主下载器生效的代理数量.</returns>
    /// <remarks>
    /// 同 <see cref="FollowRedirects"/>：这一层不自己发请求，只负责把设置交给真正发请求的下载器。
    /// 漏了这一步，引擎侧写得再对也到不了发请求那一层（第 60 项就是这么栽的）。
    /// </remarks>
    public int ApplyProxyConfig(RunProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var applied = 0;
        if (this.primary is IProxyConfigSink primarySink)
        {
            applied = primarySink.ApplyProxyConfig(options);
        }

        if (this.fallback is IProxyConfigSink fallbackSink)
        {
            fallbackSink.ApplyProxyConfig(options);
        }

        return applied;
    }

    /// <summary>
    /// 应用本轮渲染设置.
    /// </summary>
    /// <param name="options">本轮设置.</param>
    /// <remarks>
    /// 这一层只做两件事：记住"是否允许渲染"（决定要不要起浏览器），把选择器与上限继续转给
    /// 真正渲染的下载器。判断是否渲染放在 <see cref="DownloadAsync"/> 里，
    /// 因为只有拿到直连结果之后才知道这一页是不是壳。
    /// </remarks>
    public void ApplyHeadlessOptions(RunHeadlessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        this.javascriptEnabled = options.Enabled;
        this.javascriptTimeoutSeconds = options.TimeoutSeconds;

        if (options.Enabled == false)
        {
            this.logger.LogWarning(
                "本轮关闭 JS 渲染（enableJavascript=false）：判定为壳页的页面不再启动浏览器，按 shell-only 记账");
        }
        else if (options.Enabled == true)
        {
            this.logger.LogInformation("本轮允许 JS 渲染（enableJavascript=true）");
        }

        // 上限从这一层就能收紧：外壳的 deadline 与浏览器内部的导航超时是两道闸，
        // 只改内层的话，请求体给 2 秒仍会等满外层 45 秒
        if (this.fallback is IHeadlessRenderSink fallbackSink)
        {
            fallbackSink.ApplyHeadlessOptions(options);
        }
    }

    /// <summary>
    /// 初始化 <see cref="HeadlessFallbackDownloader"/> 类的新实例。
    /// </summary>
    /// <param name="primary">主下载器，负责常规直连抓取。</param>
    /// <param name="fallback">兜底下载器，负责动态页面渲染。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="minVisibleTextLength">可见文字阈值，低于该值视为壳页面。</param>
    public HeadlessFallbackDownloader(
        IDownloader primary,
        IDownloader fallback,
        ILogger<HeadlessFallbackDownloader>? logger = null,
        int minVisibleTextLength = HeadlessRenderPolicy.DefaultMinVisibleTextLength)
    {
        this.primary = primary ?? throw new ArgumentNullException(nameof(primary));
        this.fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        this.logger = logger ?? NullLogger<HeadlessFallbackDownloader>.Instance;
        this.minVisibleTextLength = minVisibleTextLength;
    }

    /// <summary>
    /// Gets or sets 可见文字阈值：低于该长度的页面才交给浏览器（调大 = 更多页面走浏览器）.
    /// </summary>
    public int MinVisibleTextLength
    {
        get => this.minVisibleTextLength;
        set => this.minVisibleTextLength = value;
    }

    /// <summary>
    /// Gets or sets 壳页按域名的诊断（未注册时为 null，此时只打印不聚合）.
    /// </summary>
    public ShellPageDiagnostics? Diagnostics { get; set; }

    /// <summary>
    /// Gets or sets 按主机名覆盖的可见文字阈值（未配置时为 null，全部走 <see cref="MinVisibleTextLength"/>）.
    /// </summary>
    /// <remarks>
    /// 一个全局阈值会同时误伤两端：正文靠接口的 SPA 嫌它小（漏判、留半壳），
    /// 静态小页嫌它大（每抓一次白起一次浏览器）。按站点覆盖就是让这两类各用各的数。
    /// </remarks>
    public IReadOnlyDictionary<string, int>? MinVisibleTextLengthByDomain { get; set; }

    /// <summary>
    /// Gets or sets 浏览器兜底的墙钟上限（含首次启动浏览器）；为零或负表示用兜底下载器自己的 Timeout.
    /// </summary>
    public TimeSpan FallbackTimeout { get; set; }

    /// <summary>
    /// Gets or sets 连续超时多少次后隔离浏览器通路.
    /// </summary>
    public int QuarantineThreshold { get; set; } = 2;

    /// <summary>
    /// Gets or sets 隔离时长.
    /// </summary>
    public TimeSpan QuarantineDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 并发请求数，交由主下载器决定。
    /// </summary>
    public int ConcurrentRequests
    {
        get => this.primary.ConcurrentRequests;
        set => this.primary.ConcurrentRequests = value;
    }

    /// <summary>
    /// 超时时间，交由主下载器决定。
    /// </summary>
    public TimeSpan Timeout
    {
        get => this.primary.Timeout;
        set => this.primary.Timeout = value;
    }

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        await this.primary.InitializeAsync();

        // 兜底下载器也要初始化：漏掉这一步时，命中壳页面会在 DownloadAsync 里抛
        // "HeadlessDownloader 尚未初始化"，等于兜底永远不生效。
        if (!ReferenceEquals(this.primary, this.fallback))
        {
            await this.fallback.InitializeAsync();
        }
    }

    /// <inheritdoc/>
    public async Task<DownloadResult> DownloadAsync(CrawlRequest request)
    {
        var httpResult = await this.primary.DownloadAsync(request);

        // 429 / 反爬拦截是域名在拒绝我们，不是"页面需要 JS 渲染"：
        // 这时候再用浏览器去拉同一个域名，等于换个方式继续顶限流，还会把封禁信号洗成"成功"。
        if (IsBlockedResult(httpResult))
        {
            this.logger.LogWarning(
                "Primary download blocked (HTTP {Status} {ErrorType}), skip headless fallback: {Url}",
                httpResult!.StatusCode,
                httpResult.ErrorType,
                request.Url);

            return httpResult;
        }

        // 请求体给的 timeoutSeconds 到点先放弃，说明的是"这个站这段时间不回话"，不是"页面要 JS 渲染"：
        // 交给浏览器重试等于把 2 秒的预算放大成 2 秒 + 一次渲染，还会把超时信号洗成一次成功的抓取。
        if (IsRequestTimeoutResult(httpResult))
        {
            this.logger.LogWarning(
                "Primary download timed out, skip headless fallback: {Url} ({Error})",
                request.Url,
                httpResult!.ErrorMessage);

            return httpResult;
        }

        // 阈值按站点取：全局值兜底，配了覆盖的站用自己的数（同一个数喂所有站必然误伤一端）
        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            request.Url,
            this.minVisibleTextLength,
            this.MinVisibleTextLengthByDomain);

        if (!HeadlessRenderPolicy.ShouldRender(httpResult, threshold))
        {
            return httpResult;
        }

        // 重定向链被拒（followRedirects=false 的 3xx / 跳数超限 / 协议不允许 / https→http 降级）
        // 是"这条链本身不该跟"，浏览器发同一个请求只会再撞一次同样的 3xx，还会把失败洗成一次成功抓取
        if (httpResult != null
            && !httpResult.IsSuccess
            && string.Equals(httpResult.ErrorType, "Redirect", StringComparison.OrdinalIgnoreCase))
        {
            this.logger.LogWarning(
                "Primary download rejected the redirect chain, skip headless fallback: {Url} ({Error})",
                request.Url,
                httpResult.ErrorMessage);

            return httpResult;
        }

        this.logger.LogInformation(
            "Content looks JS-rendered (html {HtmlChars} chars, visible text {TextChars} chars), falling back to headless: {Url}",
            httpResult?.Content?.Length ?? 0,
            HeadlessRenderPolicy.VisibleTextLength(httpResult?.Content),
            request.Url);

        // 请求体明确关掉渲染：这一页确实需要 JS，但这一轮不允许起浏览器。
        // 不能静静地返回直连结果 —— 那会让 SPA 站点以"0 失败"掩盖一堆空内容（ContentQuality=ShellOnly 才是实话）
        if (this.javascriptEnabled == false)
        {
            if (httpResult != null)
            {
                this.MarkShellOnly(httpResult, request.Url, "JS rendering disabled by request (enableJavascript=false)");
            }

            return httpResult ?? new DownloadResult
            {
                Url = request.Url,
                IsSuccess = false,
                ErrorType = "HeadlessDisabled",
                ErrorMessage = "JS rendering disabled by request and primary returned no result",
            };
        }

        // 浏览器通路被隔离时跳过调用，直接落到下面"兜底失败"的处理：坏掉的浏览器
        // 不该让每一页都白等一个超时，但内容仍要按"判定需要渲染却没渲染出来"记账
        DownloadResult? rendered = null;
        var now = DateTimeOffset.UtcNow;
        if (now < this.quarantinedUntil)
        {
            this.logger.LogWarning(
                "Headless fallback quarantined for another {Remaining}s ({TimeoutCount} consecutive timeouts): {Url}",
                (int)Math.Ceiling((this.quarantinedUntil - now).TotalSeconds),
                this.consecutiveTimeouts,
                request.Url);
        }
        else
        {
            rendered = await this.RenderWithDeadlineAsync(request);
        }

        if (rendered != null && rendered.IsSuccess && !string.IsNullOrWhiteSpace(rendered.Content))
        {
            // 保留原始状态码便于排障：渲染成功时以浏览器返回的状态码为准
            rendered.Url = request.Url;

            // 浏览器自己会跟随跳转，渲染出来的就是"最终页面"，但它不知道直连那一轮解析出的落地地址。
            // 不回填的话，凡是走 headless 兜底的页 FinalUrl 都是空 —— 解析层只好退回原始地址，
            // 302 之后的相对链接又会错。直连那轮已经算出来了，直接继承；主下载没结果时退回请求地址。
            if (string.IsNullOrEmpty(rendered.FinalUrl))
            {
                rendered.FinalUrl = HeadlessRenderPolicy.ResolveFinalUrl(httpResult?.FinalUrl, request.Url);
            }

            return rendered;
        }

        this.logger.LogWarning("Headless fallback failed, returning original HTTP result: {Url}", request.Url);

        if (httpResult != null)
        {
            // 渲染失败但接口抓到了：SPA 的结构化数据往往只在 XHR 里，比空的直连 HTML 值钱，先挂过去
            if (rendered?.ApiResponses is { Count: > 0 } captured)
            {
                httpResult.ApiResponses = captured;
                this.logger.LogInformation(
                    "Kept {Count} captured API responses from failed headless render: {Url}",
                    captured.Count,
                    request.Url);
            }
            else
            {
                // 判定该渲染、也确实没渲染出来：这份内容就是空壳。
                // 打上标记让统计单独计数，否则 SPA 站点会以“0 失败”掩盖一堆没内容的记录。
                this.MarkShellOnly(httpResult, request.Url, "needs JS rendering, nothing captured");
            }

            return httpResult;
        }

        if (rendered != null)
        {
            if (rendered.ApiResponses.Count == 0)
            {
                this.MarkShellOnly(rendered, request.Url, "render returned no content");
            }

            return rendered;
        }

        // 两条路径都没拿到结果时也必须返回确定对象：调用方拿 null 会直接空引用，
        // 这里显式给一个失败结果，让上层按普通下载失败处理（可重试、可统计）。
        return new DownloadResult
        {
            Url = request.Url,
            IsSuccess = false,
            ErrorMessage = "headless fallback returned no result",
        };
    }

    /// <summary>
    /// 标记"判定需要渲染、但没拿到渲染结果"的壳页，并记一笔按域名的诊断。
    /// </summary>
    /// <param name="result">要打标记的下载结果。</param>
    /// <param name="url">页面地址。</param>
    /// <param name="reason">日志里的原因说明。</param>
    private void MarkShellOnly(DownloadResult result, string url, string reason)
    {
        result.ContentQuality = ContentQuality.ShellOnly;

        // 可见文字长度是调 minVisibleTextLength 的直接依据：调大前先看这个站到底是"一点文字都没有"
        // 还是"导航文字够、正文靠 JS"，两种情况该调的方向完全不同。
        var visible = HeadlessRenderPolicy.VisibleTextLength(result.Content);
        var html = result.Content?.Length ?? 0;

        this.logger.LogWarning(
            "Page kept as shell-only ({Reason}; visible text {VisibleChars} chars, html {HtmlChars} chars): {Url}",
            reason,
            visible,
            html,
            url);

        this.Diagnostics?.Record(url, visible, html);
    }

    /// <summary>
    /// 在墙钟上限内跑一次浏览器渲染；超时返回 null，并把浏览器通路按阈值隔离.
    /// </summary>
    /// <param name="request">爬取请求.</param>
    /// <returns>渲染结果；超时或抛异常时为 null.</returns>
    private async Task<DownloadResult?> RenderWithDeadlineAsync(CrawlRequest request)
    {
        var timeout = this.FallbackTimeout > TimeSpan.Zero ? this.FallbackTimeout : this.fallback.Timeout;
        if (this.javascriptTimeoutSeconds > 0)
        {
            // 请求体给了更紧的上限就照办：外壳这道闸比浏览器内部那道更外圈，
            // 不在这里收口的话，2 秒的预算仍会被外层 45 秒放大
            var requested = TimeSpan.FromSeconds(this.javascriptTimeoutSeconds);
            timeout = timeout > TimeSpan.Zero && timeout < requested ? timeout : requested;
        }

        if (timeout <= TimeSpan.Zero)
        {
            timeout = TimeSpan.FromSeconds(45);
        }

        var outerToken = request.CancellationToken;
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        // 刻意不用 using：超时后浏览器任务可能还在跑并持有这个令牌，
        // 立刻 Dispose 会让它拿到 ObjectDisposedException；只在"确实已经结束"时释放
        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken ?? CancellationToken.None);
        var settled = false;

        // 把"到点就取消"的令牌交给兜底下载器：Playwright 的等待与信号量都能被它叫停。
        // 只靠调用方 WaitAsync 超时的话，浏览器任务仍挂在后台占着页面并发名额。
        request.CancellationToken = timeoutCts.Token;
        timeoutCts.CancelAfter(timeout);

        try
        {
            // Task.Run 把"同步前缀"挪出调用线程：Playwright 首次拉起驱动/浏览器实测同步阻塞 14s，
            // 直接在调用线程上 await DownloadAsync 时，这段阻塞根本不经过 WaitAsync，
            // 上限设 2s 也会真的跑 16s（实测日志：timed out after 16275ms (limit 2s)）。
            var renderTask = Task.Run(() => this.fallback.DownloadAsync(request));
            var rendered = await renderTask
                .WaitAsync(timeout, outerToken ?? CancellationToken.None);

            settled = true;

            // 拿到结果（哪怕结果是失败）就说明通路是活的，清零计数
            this.consecutiveTimeouts = 0;
            return rendered;
        }
        catch (TimeoutException)
        {
            settled = true;
            this.OnFallbackTimeout(request.Url, timeout, startedAt);
            return null;
        }
        catch (OperationCanceledException) when (!(outerToken?.IsCancellationRequested ?? false))
        {
            settled = true;

            // 兜底下载器把我们的取消令牌转成了 OCE（Playwright 常见表现），同样按超时记账
            this.OnFallbackTimeout(request.Url, timeout, startedAt);
            return null;
        }
        catch (Exception ex)
        {
            settled = true;
            this.logger.LogWarning(ex, "Headless fallback threw, returning original HTTP result: {Url}", request.Url);
            return null;
        }
        finally
        {
            request.CancellationToken = outerToken;

            if (settled)
            {
                timeoutCts.Dispose();
            }
            else
            {
                // 任务还在后台：先叫停，再交给 GC（不能 Dispose 掉它正在等的令牌）
                timeoutCts.Cancel();
            }
        }
    }

    /// <summary>
    /// 记录一次兜底超时，达到阈值就把浏览器通路隔离一段时间.
    /// </summary>
    /// <param name="url">超时的 URL.</param>
    /// <param name="timeout">本次使用的上限.</param>
    /// <param name="startedAt">开始时刻（Stopwatch 时间戳）.</param>
    private void OnFallbackTimeout(string url, TimeSpan timeout, long startedAt)
    {
        var elapsedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        this.consecutiveTimeouts++;

        this.logger.LogWarning(
            "Headless fallback timed out after {Elapsed}ms (limit {Limit}s, consecutive: {Count}). URL is kept with its HTTP result: {Url}",
            elapsedMs,
            (int)timeout.TotalSeconds,
            this.consecutiveTimeouts,
            url);

        if (this.QuarantineThreshold > 0 && this.consecutiveTimeouts >= this.QuarantineThreshold)
        {
            this.quarantinedUntil = DateTimeOffset.UtcNow + this.QuarantineDuration;
            this.logger.LogError(
                "Headless browser lane quarantined for {Minutes} min after {Count} consecutive timeouts. "
                + "Pages will keep their HTTP result (and be counted as shell-only) until it expires; "
                + "check playwright install chromium / PLAYWRIGHT_BROWSERS_PATH.",
                (int)this.QuarantineDuration.TotalMinutes,
                this.consecutiveTimeouts);
        }
    }

    /// <summary>
    /// 判断下载结果是否属于"域名在拒绝我们"（限流 / 反爬），这类结果不该再走浏览器渲染.
    /// </summary>
    /// <param name="result">主下载器结果.</param>
    /// <returns>是否属于封禁类失败.</returns>
    private static bool IsBlockedResult(DownloadResult? result)
    {
        if (result == null || result.IsSuccess)
        {
            return false;
        }

        return result.StatusCode == 429 ||
               string.Equals(result.ErrorType, "AntiBot", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(result.ErrorType, "RateLimited", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断下载结果是否属于"这一轮请求预算用完了"（响应头没在 timeoutSeconds 内回来）.
    /// </summary>
    /// <param name="result">主下载器结果.</param>
    /// <returns>是否属于请求预算超时.</returns>
    /// <remarks>
    /// 两个判据取或：<c>ErrorType</c> 是正常路径打的标记；文案兜底是为了盖住
    /// <c>IErrorHandlingService</c> 另建结果对象、字段填得不全的情况——两种都命中同一件事，不能漏。
    /// </remarks>
    private static bool IsRequestTimeoutResult(DownloadResult? result)
    {
        if (result == null || result.IsSuccess)
        {
            return false;
        }

        return string.Equals(result.ErrorType, "Timeout", StringComparison.OrdinalIgnoreCase)
               || string.Equals(result.ErrorType, "TimeoutHeader", StringComparison.OrdinalIgnoreCase)
               || string.Equals(result.ErrorType, "TimeoutBody", StringComparison.OrdinalIgnoreCase)
               || (result.ErrorMessage?.Contains("请求超时", StringComparison.Ordinal) ?? false);
    }

    /// <inheritdoc/>
    public async Task ShutdownAsync()
    {
        await this.primary.ShutdownAsync();

        if (!ReferenceEquals(this.primary, this.fallback))
        {
            await this.fallback.ShutdownAsync();
        }
    }
}