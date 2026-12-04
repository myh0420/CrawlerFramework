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
}