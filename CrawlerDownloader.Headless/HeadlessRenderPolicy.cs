// CrawlerDownloader.Headless/HeadlessRenderPolicy.cs
using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerDownloader.Headless;

/// <summary>
/// 判定一次 HTTP 抓取结果是否需要交给无头浏览器重新渲染。
/// </summary>
/// <remarks>
/// 判定目标是把"服务端直出页面"和"JS 渲染壳页面"区分开，避免整站都走浏览器。
/// 规则全部基于可观察特征，便于单元测试与按站点调参。
/// </remarks>
public static class HeadlessRenderPolicy
{
    /// <summary>
    /// 低于该长度的 HTML 通常只是壳页面（主体由 JS 注入）。
    /// </summary>
    public const int DefaultMinContentLength = 2048;

    /// <summary>
    /// 空根节点标记，命中说明页面结构存在但内容尚未注入。
    /// </summary>
    private static readonly string[] EmptyRootMarkers =
    [
        "<div id=\"app\"></div>",
        "<div id=\"root\"></div>",
        "<div id=\"___gatsby\"></div>",
    ];

    /// <summary>
    /// 服务端注入数据的脚本标记，命中说明 HTML 里已有内容，无需再渲染。
    /// </summary>
    private static readonly string[] HydrationMarkers =
    [
        "__NEXT_DATA__",
        "__NUXT__",
        "__INITIAL_STATE__",
        "window.__APOLLO_STATE__",
    ];

    /// <summary>
    /// 明确提示需要启用 JavaScript 的文案标记。
    /// </summary>
    private static readonly string[] NoScriptMarkers =
    [
        "please enable javascript",
        "请启用 javascript",
        "请启用javascript",
        "enable javascript to continue",
    ];

    /// <summary>
    /// 这些状态码表示资源本身不存在或请求不合法，用浏览器重放也不会变好，直接放弃渲染。
    /// </summary>
    /// <remarks>
    /// 401/403/429 不在其中：它们通常是反爬或限流造成的拦截，真实浏览器往往能通过，值得重试。
    /// </remarks>
    private static readonly HashSet<int> NonRenderableStatusCodes = [400, 404, 405, 410, 422];

    /// <summary>
    /// 判断是否需要用无头浏览器重新渲染。
    /// </summary>
    /// <param name="httpResult">HTTP 直连抓取结果；为 null 表示未抓到。</param>
    /// <param name="minContentLength">判定为"内容过短"的阈值。</param>
    /// <returns>true 表示应改用无头浏览器渲染。</returns>
    public static bool ShouldRender(DownloadResult? httpResult, int minContentLength = DefaultMinContentLength)
    {
        if (httpResult == null)
        {
            return true;
        }

        // 404/410 这类状态码说明资源不在，渲染只会白烧一次浏览器
        if (httpResult.StatusCode > 0 && NonRenderableStatusCodes.Contains(httpResult.StatusCode))
        {
            return false;
        }

        if (!httpResult.IsSuccess)
        {
            return true;
        }

        var content = httpResult.Content;
        if (string.IsNullOrWhiteSpace(content))
        {
            return true;
        }

        if (content.Length < minContentLength)
        {
            return true;
        }

        if (ContainsAny(content, NoScriptMarkers))
        {
            return true;
        }

        // 有空的挂载节点，且没有服务端注入的数据，说明内容要靠 JS 拉取
        var hasEmptyRoot = ContainsAny(content, EmptyRootMarkers);
        var hasHydration = ContainsAny(content, HydrationMarkers);
        if (hasEmptyRoot && !hasHydration)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// 判断文本是否命中任一标记（忽略大小写）。
    /// </summary>
    /// <param name="content">待检查文本。</param>
    /// <param name="markers">标记集合。</param>
    /// <returns>命中返回 true。</returns>
    private static bool ContainsAny(string content, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (content.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}