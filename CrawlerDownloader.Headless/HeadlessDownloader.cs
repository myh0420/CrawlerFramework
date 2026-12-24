// CrawlerDownloader.Headless/HeadlessDownloader.cs
using System.Diagnostics;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;

namespace CrawlerFramework.CrawlerDownloader.Headless;

/// <summary>
/// 基于 Playwright 的无头浏览器下载器。
/// </summary>
/// <remarks>
/// <para>作为下载器插件使用：优先级低于 AdvancedDownloader，只有在直连抓取拿不到有效内容时才会被调用。</para>
/// <para>浏览器实例全局复用，每次请求只新建 Context/Page，避免反复启动浏览器带来的秒级开销。</para>
/// </remarks>
public class HeadlessDownloader : IDownloader, IPlugin, IHeadlessRenderSink, IDownloadPolicySink
{
    /// <summary>
    /// 日志记录器。
    /// </summary>
    private readonly ILogger<HeadlessDownloader> logger;

    /// <summary>
    /// 本轮需要在页面上等到的选择器；空表示只等网络静默。
    /// </summary>
    private IReadOnlyList<string> runtimeWaitSelectors = [];

    /// <summary>
    /// 本轮导航上限（秒）；小于等于 0 表示用 <see cref="HeadlessOptions.NavigationTimeout"/>。
    /// </summary>
    private int runtimeTimeoutSeconds;

    /// <summary>
    /// 配置。
    /// </summary>
    private readonly HeadlessOptions options;

    /// <summary>
    /// 页面并发闸门。
    /// </summary>
    private readonly SemaphoreSlim pageGate;

    /// <summary>
    /// 初始化闸门，保证浏览器只被并发创建一次。
    /// </summary>
    private readonly SemaphoreSlim initGate = new (1, 1);

    /// <summary>
    /// 初始化失败原因；非空表示本进程不再重试（通常是浏览器未安装）。
    /// </summary>
    private string? initializationError;

    /// <summary>
    /// Playwright 实例。
    /// </summary>
    private IPlaywright? playwright;

    /// <summary>
    /// 复用的浏览器实例。
    /// </summary>
    private IBrowser? browser;

    /// <summary>
    /// 是否已初始化。
    /// </summary>
    private bool initialized;

    /// <summary>
    /// 初始化 <see cref="HeadlessDownloader"/> 类的新实例（供插件加载器反射创建）。
    /// </summary>
    public HeadlessDownloader()
        : this(null, null)
    {
    }

    /// <summary>
    /// 初始化 <see cref="HeadlessDownloader"/> 类的新实例。
    /// </summary>
    /// <param name="logger">日志记录器。</param>
    /// <param name="options">配置项。</param>
    public HeadlessDownloader(ILogger<HeadlessDownloader>? logger, HeadlessOptions? options)
    {
        this.logger = logger ?? NullLogger<HeadlessDownloader>.Instance;
        this.options = options ?? new HeadlessOptions();
        this.pageGate = new SemaphoreSlim(Math.Max(1, this.options.MaxConcurrentPages));
    }

    /// <inheritdoc/>
    public string PluginName => "HeadlessDownloader";

    /// <inheritdoc/>
    public string Version => "1.0.0";

    /// <inheritdoc/>
    public string Description => "基于 Playwright 的动态页面渲染下载器，作为直连抓取失败后的兜底";

    /// <inheritdoc/>
    public PluginType PluginType => PluginType.Downloader;

    /// <inheritdoc/>
    public string Author => "CrawlerFramework";

    /// <inheritdoc/>
    public Type EntryPointType => typeof(HeadlessDownloader);

    /// <summary>
    /// 插件优先级：低于 AdvancedDownloader(10)，保证直连优先、浏览器兜底。
    /// </summary>
    public int Priority => 5;

    /// <inheritdoc/>
    public int ConcurrentRequests { get; set; } = 2;

    /// <inheritdoc/>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc/>
    /// <remarks>
    /// 这里刻意不启动浏览器：Chromium 首次启动要数秒，放在监控服务启动路径上会把 /start 拖到超时；
    /// 而且浏览器没装时不应该让整个服务起不来。真正的启动推迟到第一次渲染（见 <see cref="DownloadAsync"/>）。
    /// </remarks>
    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// 惰性启动浏览器，失败原因缓存下来，避免每页都重试一遍。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (this.initialized && this.browser != null)
        {
            return;
        }

        await this.initGate.WaitAsync(cancellationToken);
        try
        {
            if (this.initialized && this.browser != null)
            {
                return;
            }

            if (this.initializationError != null)
            {
                throw new InvalidOperationException(this.initializationError);
            }

            try
            {
                this.playwright ??= await Playwright.CreateAsync();
                this.browser ??= await this.playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = this.options.Headless,
                    Args = this.options.LaunchArgs,
                });
            }
            catch (Exception ex)
            {
                this.initializationError =
                    $"Playwright 浏览器启动失败（{ex.Message}）。请先执行 playwright install chromium，"
                    + "或把 PLAYWRIGHT_BROWSERS_PATH 指向已安装的浏览器目录后重启服务。";
                this.logger.LogError(ex, "{Message}", this.initializationError);
                throw new InvalidOperationException(this.initializationError, ex);
            }

            this.initialized = true;
            this.logger.LogInformation(
                "HeadlessDownloader initialized (headless: {Headless}, maxConcurrentPages: {Concurrency})",
                this.options.Headless,
                this.options.MaxConcurrentPages);
        }
        finally
        {
            this.initGate.Release();
        }
    }

    /// <summary>
    /// 应用本轮渲染设置.
    /// </summary>
    /// <param name="options">本轮设置.</param>
    /// <remarks>
    /// 这里只记"怎么等"（选择器、导航上限）。"要不要渲染"由外壳
    /// <c>HeadlessFallbackDownloader</c> 决定 —— 它拿到直连结果才知道这一页是不是壳，
    /// 在这层判断会变成"先起浏览器再看要不要用"。
    /// </remarks>
    public void ApplyHeadlessOptions(RunHeadlessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        this.runtimeWaitSelectors = options.WaitForSelectors ?? [];
        this.runtimeTimeoutSeconds = options.TimeoutSeconds;

        if (this.runtimeWaitSelectors.Count > 0)
        {
            this.logger.LogInformation(
                "本轮渲染：导航上限 {Seconds}s，等待 {Count} 个选择器（{Selectors}）",
                this.EffectiveNavigationTimeout.TotalSeconds,
                this.runtimeWaitSelectors.Count,
                string.Join(", ", this.runtimeWaitSelectors));
        }
    }

    /// <summary>
    /// 应用本轮下载策略.
    /// </summary>
    /// <param name="options">本轮策略.</param>
    /// <remarks>
    /// 渲染路径没有 <c>Accept-Encoding</c> 的概念（浏览器自己协商），只需要跟 <c>includeRawData</c>：
    /// 关掉之后渲染结果只留解码后的 HTML，不再额外保留一份 UTF-8 字节 ——
    /// 两份表示同一段内容，只存一份才和直连路径的行为一致。
    /// </remarks>
    public void ApplyDownloadPolicy(RunDownloadPolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.IncludeRawData is bool includeRaw)
        {
            this.options.IncludeRawData = includeRaw;
            this.logger.LogInformation(
                "本轮渲染结果{Policy}原始字节（includeRawData={Value}）",
                includeRaw ? "保留" : "不保留",
                includeRaw);
        }
    }

    /// <summary>
    /// Gets 本次导航实际使用的上限.
    /// </summary>
    private TimeSpan EffectiveNavigationTimeout =>
        this.runtimeTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(this.runtimeTimeoutSeconds)
            : this.options.NavigationTimeout;

    /// <inheritdoc/>
    public async Task<DownloadResult> DownloadAsync(CrawlRequest request)
    {
        var cancellationToken = request.CancellationToken ?? CancellationToken.None;

        try
        {
            await this.EnsureInitializedAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // 浏览器起不来只影响这一页的渲染，不向上抛，让调用方按普通下载失败处理
            return new DownloadResult
            {
                Url = request.Url,
                StatusCode = 0,
                IsSuccess = false,
                ErrorType = "HeadlessInit",
                ErrorMessage = ex.Message,
                RequestId = request.RequestId,
            };
        }

        var stopwatch = Stopwatch.StartNew();
        await this.pageGate.WaitAsync(cancellationToken);

        try
        {
            await using var context = await this.browser.NewContextAsync(new BrowserNewContextOptions
            {
                UserAgent = string.IsNullOrWhiteSpace(this.options.UserAgent) ? null : this.options.UserAgent,
                Locale = this.options.Locale,
            });

            if (this.options.BlockHeavyResources)
            {
                await context.RouteAsync("**/*", route =>
                {
                    var resourceType = route.Request.ResourceType;
                    var shouldBlock = resourceType is "image" or "media" or "font";
                    return shouldBlock ? route.AbortAsync() : route.ContinueAsync();
                });
            }

            var page = await context.NewPageAsync();
            page.SetDefaultTimeout((float)this.EffectiveNavigationTimeout.TotalMilliseconds);

            // 渲染前挂监听：SPA 的正文常来自接口 JSON，DOM 里反而拿不到
            ApiResponseCollector? apiCollector = null;
            if (this.options.CaptureApiResponses)
            {
                apiCollector = new ApiResponseCollector(this.options.MaxCapturedResponses, this.options.MaxCapturedResponseChars);
                page.Response += async (_, response) =>
                {
                    try
                    {
                        var contentType = response.Headers.TryGetValue("content-type", out var rawContentType)
                            ? rawContentType
                            : string.Empty;
                        if (!ApiResponseCollector.IsCandidate(response.Status, contentType, response.Request.ResourceType))
                        {
                            return;
                        }

                        var body = await response.BodyAsync().ConfigureAwait(false);
                        apiCollector.TryAdd(response.Url, response.Status, contentType, body);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogDebug(ex, "Failed to capture API response: {Url}", response.Url);
                    }
                };
            }

            var response = await page.GotoAsync(request.Url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = (float)this.EffectiveNavigationTimeout.TotalMilliseconds,
            });

            // 请求体点名要等的选择器：SPA 把正文挂在某个节点上时，只等 NetworkIdle
            // 可能在接口回来之前就取 DOM（拿到空列表）。等不到不失败——超时记 debug 继续取当前 DOM，
            // 因为"缺一个选择器"不等于"整页没抓到"，真正的好坏由可见文字量判断
            foreach (var selector in this.runtimeWaitSelectors)
            {
                if (string.IsNullOrWhiteSpace(selector))
                {
                    continue;
                }

                try
                {
                    await page.WaitForSelectorAsync(
                        selector,
                        new PageWaitForSelectorOptions { Timeout = (float)this.EffectiveNavigationTimeout.TotalMilliseconds });
                }
                catch (PlaywrightException ex)
                {
                    this.logger.LogDebug(ex, "等待选择器超时，继续取当前 DOM: {Selector} @ {Url}", selector, request.Url);
                }
            }

            // 等待异步渲染完成；长轮询页面不会进入 idle，超时后继续取当前 DOM
            try
            {
                await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions
                {
                    Timeout = (float)this.options.NetworkIdleTimeout.TotalMilliseconds,
                });
            }
            catch (PlaywrightException)
            {
                this.logger.LogDebug("NetworkIdle 超时，使用当前 DOM 继续: {Url}", request.Url);
            }

            var html = await page.ContentAsync();
            stopwatch.Stop();

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (response != null)
            {
                foreach (var header in response.Headers)
                {
                    headers[header.Key] = header.Value;
                }
            }

            // 渲染结果同样要算内容指纹：直连、无头两条路径的 ContentSha256 必须同源同算法，
            // 否则同一条记录换了兜底路径就"看起来变了"。字节只编码一次，关掉 RawData 也照样能算。
            var renderedBytes = System.Text.Encoding.UTF8.GetBytes(html ?? string.Empty);
            var renderedSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(renderedBytes)).ToLowerInvariant();

            return new DownloadResult
            {
                Url = request.Url,
                Content = html,
                RawData = this.options.IncludeRawData ? renderedBytes : [],

                // 渲染结果也要带长度：否则落库 ContentLength=0，统计里看不出这次到底抓到多少内容
                ContentLength = html?.Length ?? 0,
                ContentSha256 = renderedSha256,
                ContentType = headers.TryGetValue("content-type", out var contentType) ? contentType : "text/html",
                StatusCode = response?.Status ?? 0,
                DownloadTimeMs = stopwatch.ElapsedMilliseconds,
                Headers = headers,
                IsSuccess = response?.Ok ?? false,
                RequestId = request.RequestId,
                ApiResponses = apiCollector?.Captured.ToList() ?? [],
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            this.logger.LogError(ex, "Headless render failed for {Url}", request.Url);

            return new DownloadResult
            {
                Url = request.Url,
                StatusCode = 0,
                DownloadTimeMs = stopwatch.ElapsedMilliseconds,
                IsSuccess = false,
                ErrorType = "HeadlessRender",
                ErrorMessage = ex.Message,
                RequestId = request.RequestId,
            };
        }
        finally
        {
            this.pageGate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task ShutdownAsync()
    {
        if (this.browser != null)
        {
            await this.browser.CloseAsync();
            this.browser = null;
        }

        this.playwright?.Dispose();
        this.playwright = null;
        this.initialized = false;
    }
}