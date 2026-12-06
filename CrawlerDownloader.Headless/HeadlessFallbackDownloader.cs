// CrawlerDownloader.Headless/HeadlessFallbackDownloader.cs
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
public class HeadlessFallbackDownloader : IDownloader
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
    /// 日志记录器。
    /// </summary>
    private readonly ILogger<HeadlessFallbackDownloader> logger;

    /// <summary>
    /// 判定为"内容过短"的阈值。
    /// </summary>
    private readonly int minContentLength;

    /// <summary>
    /// 初始化 <see cref="HeadlessFallbackDownloader"/> 类的新实例。
    /// </summary>
    /// <param name="primary">主下载器，负责常规直连抓取。</param>
    /// <param name="fallback">兜底下载器，负责动态页面渲染。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="minContentLength">内容长度阈值，低于该值视为壳页面。</param>
    public HeadlessFallbackDownloader(
        IDownloader primary,
        IDownloader fallback,
        ILogger<HeadlessFallbackDownloader>? logger = null,
        int minContentLength = HeadlessRenderPolicy.DefaultMinContentLength)
    {
        this.primary = primary ?? throw new ArgumentNullException(nameof(primary));
        this.fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        this.logger = logger ?? NullLogger<HeadlessFallbackDownloader>.Instance;
        this.minContentLength = minContentLength;
    }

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

        if (!HeadlessRenderPolicy.ShouldRender(httpResult, this.minContentLength))
        {
            return httpResult;
        }

        this.logger.LogInformation(
            "Content looks JS-rendered ({Length} chars), falling back to headless: {Url}",
            httpResult?.Content?.Length ?? 0,
            request.Url);

        DownloadResult? rendered = null;
        try
        {
            rendered = await this.fallback.DownloadAsync(request);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Headless fallback threw, returning original HTTP result: {Url}", request.Url);
        }

        if (rendered != null && rendered.IsSuccess && !string.IsNullOrWhiteSpace(rendered.Content))
        {
            // 保留原始状态码便于排障：渲染成功时以浏览器返回的状态码为准
            rendered.Url = request.Url;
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
                httpResult.ContentQuality = ContentQuality.ShellOnly;
                this.logger.LogWarning(
                    "Page kept as shell-only (needs JS rendering, nothing captured): {Url}",
                    request.Url);
            }

            return httpResult;
        }

        if (rendered != null)
        {
            if (rendered.ApiResponses.Count == 0)
            {
                rendered.ContentQuality = ContentQuality.ShellOnly;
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