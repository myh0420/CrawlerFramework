// CrawlerDownloader.Headless/HeadlessOptions.cs
namespace CrawlerFramework.CrawlerDownloader.Headless;

/// <summary>
/// 无头浏览器下载器配置。
/// </summary>
public class HeadlessOptions
{
    /// <summary>
    /// 是否以无头模式运行；调试时可设为 false 观察渲染过程。
    /// </summary>
    public bool Headless { get; set; } = true;

    /// <summary>
    /// 单个页面导航的超时时间。
    /// </summary>
    public TimeSpan NavigationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// DOMContentLoaded 之后等待网络静默的最长时间；长轮询站点不会真正 idle，超时即继续。
    /// </summary>
    public TimeSpan NetworkIdleTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 并发页面数；Chromium 单实例约占用 150-300MB，建议不超过 4。
    /// </summary>
    public int MaxConcurrentPages { get; set; } = 2;

    /// <summary>
    /// 是否阻断图片、字体与媒体资源，显著降低流量与等待时间。
    /// </summary>
    public bool BlockHeavyResources { get; set; } = true;

    /// <summary>
    /// 渲染时使用的 User-Agent；为空则使用浏览器默认值。
    /// </summary>
    public string? UserAgent { get; set; } = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>
    /// 渲染时使用的语言。
    /// </summary>
    public string Locale { get; set; } = "zh-CN";

    /// <summary>
    /// 浏览器启动参数。
    /// </summary>
    public string[] LaunchArgs { get; set; } =
    [
        "--no-sandbox",
        "--disable-blink-features=AutomationControlled",
    ];

    /// <summary>
    /// Gets or sets a value indicating whether 是否捕获渲染期间的 XHR/fetch JSON 响应。
    /// SPA 站点的正文往往由接口返回，捕获后可以直接读接口数据，不必依赖 DOM。
    /// </summary>
    public bool CaptureApiResponses { get; set; } = true;

    /// <summary>
    /// Gets or sets 无头浏览器兜底的墙钟上限（含首次启动浏览器）。
    /// </summary>
    /// <remarks>
    /// <see cref="NavigationTimeout"/> 只管一次导航，管不住"驱动进程起不来"：实测 Playwright 首次
    /// <c>CreateAsync/LaunchAsync</c> 卡住时不会抛超时，抓取线程会永久停在这一页上——页面既不入库
    /// 也不记错误，<c>/statistics</c> 永远是 0。这里给整条浏览器通路一个上限，超时就返回直连结果。
    /// </remarks>
    public TimeSpan FallbackTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Gets or sets 连续多少次兜底超时后隔离浏览器通路.
    /// </summary>
    public int FallbackQuarantineThreshold { get; set; } = 2;

    /// <summary>
    /// Gets or sets 隔离时长：这段时间内不再尝试浏览器渲染，只保留直连结果.
    /// </summary>
    public TimeSpan FallbackQuarantineDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets 可见文字阈值：低于该长度的页面才视为壳页面并交给浏览器。
    /// </summary>
    /// <remarks>
    /// 不用 HTML 原始长度做判据：577 字节的完整静态页会被误判成壳页（每抓一次白起一次浏览器），
    /// 而 SPA 壳页的 HTML 可能很长（内联 bundle）。调大 = 更多页面走浏览器，调小 = 更省时间。
    /// </remarks>
    public int MinVisibleTextLength { get; set; } = HeadlessRenderPolicy.DefaultMinVisibleTextLength;

    /// <summary>
    /// Gets or sets 按主机名覆盖的可见文字阈值（键为主机名，空表示全部用 <see cref="MinVisibleTextLength"/>）.
    /// </summary>
    /// <remarks>
    /// 配置写法：<c>crawlerConfig:Headless:minVisibleTextLengthByDomain:example.com = 300</c>。
    /// 匹配走 <see cref="HeadlessRenderPolicy.ResolveMinVisibleTextLength"/>：精确优先，
    /// 其次父域后缀（<c>www.example.com</c> 命中 <c>example.com</c>），多个命中取最长。
    /// </remarks>
    public Dictionary<string, int> MinVisibleTextLengthByDomain { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets 单页最多保留多少条 API 响应。
    /// </summary>
    public int MaxCapturedResponses { get; set; } = 20;

    /// <summary>
    /// Gets or sets 单条响应体最长保留字符数，超出部分截断，避免接口把存储撑爆。
    /// </summary>
    public int MaxCapturedResponseChars { get; set; } = 32768;

    /// <summary>
    /// Gets or sets a value indicating whether 渲染结果是否也写一份原始字节到 RawData。
    /// </summary>
    /// <remarks>
    /// 与 <c>crawlerConfig:Downloads:includeRawData</c> 同一个开关：直连抓取关掉之后，
    /// 无头兜底这条路径如果还写字节，等于绕过了这个开关——两处必须一致。
    /// 两边默认都是 false，由 <c>Program.cs</c> 从同一份配置一次性下发。
    /// </remarks>
    public bool IncludeRawData { get; set; }
}