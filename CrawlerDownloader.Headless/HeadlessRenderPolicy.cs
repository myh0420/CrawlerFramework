// CrawlerDownloader.Headless/HeadlessRenderPolicy.cs
using System.Text.RegularExpressions;
using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerDownloader.Headless;

/// <summary>
/// 判定一次 HTTP 抓取结果是否需要交给无头浏览器重新渲染。
/// </summary>
/// <remarks>
/// <para>判定目标是把"服务端直出页面"和"JS 渲染壳页面"区分开，避免整站都走浏览器。</para>
/// <para>
/// 判定依据是**可见文字**加结构性标记，而不是 HTML 的原始长度：一个 577 字节的静态页
/// （<c>example.com</c>）已经是完整内容，长度规则却会把它判成壳页，于是每抓一次就白起一次
/// Chromium（实测单页 20~27 秒）。反过来，SPA 壳页的 HTML 也可能很长（内联 bundle、样式），
/// 长度同样说明不了问题。
/// </para>
/// <para>
/// 因此现在的口径是：**几乎没有可见文字**、或者**空挂载节点且没有服务端注入数据**、
/// 或者**明说需要启用 JS**，才交给浏览器；有正文的页面一律用直连结果。
/// </para>
/// </remarks>
public static class HeadlessRenderPolicy
{
    /// <summary>
    /// 可见文字少于该长度即视为壳页面（脚本、样式、注释、标签都不算文字）。
    /// </summary>
    /// <remarks>
    /// 取值偏小是有意的：这里只负责识别"什么都没有"的页面，宁可漏判让个别薄页面走直连，
    /// 也不要因为阈值偏高把完整的小静态页整批丢进浏览器。需要按站点收紧时用
    /// <c>minVisibleTextLength</c> 调大即可（调大 = 更多页面走浏览器）。
    /// </remarks>
    public const int DefaultMinVisibleTextLength = 60;

    /// <summary>
    /// 空挂载节点的 id 名单：命中且节点内没有子节点，说明内容要靠 JS 注入。
    /// </summary>
    private const string EmptyRootIdPattern = "app|root|__next|___gatsby|nuxt|svelte";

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
        "you need to enable javascript",
    ];

    /// <summary>
    /// 空挂载节点：允许 id 前后带其它属性（<c>&lt;div id="root" class="x"&gt;&lt;/div&gt;</c> 也算）。
    /// </summary>
    private static readonly Regex EmptyRootRegex = new(
        $@"<div\b[^>]*\bid\s*=\s*[""'](?:{EmptyRootIdPattern})[""'][^>]*>\s*</div\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// <c>&lt;script&gt;</c> / <c>&lt;style&gt;</c> 整块，含内容。
    /// </summary>
    private static readonly Regex ScriptOrStyleRegex = new(
        @"<(script|style)\b[^>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// HTML 注释。
    /// </summary>
    private static readonly Regex CommentRegex = new(
        @"<!--.*?-->",
        RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// 任意标签。
    /// </summary>
    private static readonly Regex TagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    /// <summary>
    /// 连续空白。
    /// </summary>
    private static readonly Regex WhitespaceRegex = new(
        @"\s+",
        RegexOptions.Compiled);

    /// <summary>
    /// 按站点解析可见文字阈值：没配覆盖就用全局值。
    /// </summary>
    /// <param name="url">待抓取地址（取它的主机名）。</param>
    /// <param name="fallback">全局阈值。</param>
    /// <param name="byDomain">按主机名配置的阈值覆盖；为 null 或空表示不做覆盖。</param>
    /// <returns>本次请求实际使用的阈值。</returns>
    /// <remarks>
    /// 判"壳页"只有一个全局阈值时，两类站会被同一个数误伤：正文靠接口的 SPA 要调大，
    /// 静态小页要调小。按站点覆盖解决的是"一个站一个数"的诉求，匹配规则是：
    /// 精确匹配优先；其次按标签边界的父域匹配（<c>www.example.com</c> 命中 <c>example.com</c>），
    /// 多个父域命中取最长（最具体）的那个。<c>notexample.com</c> 不会命中 <c>example.com</c> ——
    /// 后缀匹配必须带 <c>.</c> 边界，否则相邻域名会互相串。
    /// </remarks>
    public static int ResolveMinVisibleTextLength(
        string? url,
        int fallback,
        IReadOnlyDictionary<string, int>? byDomain)
    {
        if (byDomain is not { Count: > 0 }
            || string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host))
        {
            return fallback;
        }

        var host = uri.Host;
        var bestWeight = 0;
        var resolved = fallback;

        foreach (var pair in byDomain)
        {
            var key = pair.Key?.Trim().TrimStart('.').Trim() ?? string.Empty;
            if (key.Length == 0)
            {
                continue;
            }

            var isExact = host.Equals(key, StringComparison.OrdinalIgnoreCase);
            var isSuffix = !isExact && host.EndsWith("." + key, StringComparison.OrdinalIgnoreCase);
            if (!isExact && !isSuffix)
            {
                continue;
            }

            // 精确匹配给最大权重：写了完整主机名就该压过任何父域配置
            var weight = isExact ? int.MaxValue : key.Length;
            if (weight < bestWeight)
            {
                continue;
            }

            bestWeight = weight;
            resolved = pair.Value;
        }

        return resolved;
    }

    /// <summary>
    /// 判断是否需要用无头浏览器重新渲染。
    /// </summary>
    /// <param name="httpResult">HTTP 直连抓取结果；为 null 表示未抓到。</param>
    /// <param name="minVisibleTextLength">可见文字低于该长度才算壳页面。</param>
    /// <returns>true 表示应改用无头浏览器渲染。</returns>
    public static bool ShouldRender(DownloadResult? httpResult, int minVisibleTextLength = DefaultMinVisibleTextLength)
    {
        if (httpResult == null)
        {
            return true;
        }

        // 404/410 这类状态码说明资源不在，渲染只会白烧一次浏览器
        if (HttpStatusPolicy.IsPermanentFailure(httpResult.StatusCode))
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

        // 页面自己说"要开 JS"是最强的信号，不必再算文字
        if (ContainsAny(content, NoScriptMarkers))
        {
            return true;
        }

        // 有空的挂载节点：没有服务端注入数据就得让浏览器填；有注入数据的交给解析器从 JSON 里取
        if (EmptyRootRegex.IsMatch(content))
        {
            return !ContainsAny(content, HydrationMarkers);
        }

        return VisibleTextLength(content) < minVisibleTextLength;
    }

    /// <summary>
    /// 统计 HTML 的可见文字长度：去掉脚本/样式/注释/标签后按空白折叠的长度。
    /// </summary>
    /// <param name="html">HTML 文本。</param>
    /// <returns>可见文字长度（字符数）。</returns>
    /// <remarks>
    /// 只做长度估算，不做实体解码：<c>&amp;nbsp;</c> 会占几个字符，但这不影响"有没有正文"的判断。
    /// </remarks>
    public static int VisibleTextLength(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return 0;
        }

        var text = ScriptOrStyleRegex.Replace(html, " ");
        text = CommentRegex.Replace(text, " ");
        text = TagRegex.Replace(text, " ");
        text = WhitespaceRegex.Replace(text, " ").Trim();
        return text.Length;
    }

    /// <summary>
    /// 决定渲染结果该记哪个"最终落地地址"。
    /// </summary>
    /// <param name="httpFinalUrl">直连那一轮解析出的最终地址（可能是空）。</param>
    /// <param name="requestUrl">发起请求时的地址。</param>
    /// <returns>最终落地地址。</returns>
    /// <remarks>
    /// 浏览器自己会跟随跳转，渲染出来的就是"最终页面"，但它只知道渲染这一跳的地址，
    /// 不知道直连那轮解析出的落地地址。不继承的话，凡是走 headless 兜底的页面
    /// FinalUrl 都是空，解析层只好退回原始地址，302 之后的相对链接就会拼错前缀。
    /// </remarks>
    public static string ResolveFinalUrl(string? httpFinalUrl, string requestUrl)
        => httpFinalUrl is { Length: > 0 } ? httpFinalUrl : requestUrl;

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
