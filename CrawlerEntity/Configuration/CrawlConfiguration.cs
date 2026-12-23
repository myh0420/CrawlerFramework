// CrawlerEntity/Configuration/CrawlConfiguration.cs
using  CrawlerFramework.CrawlerEntity.Enums;

namespace  CrawlerFramework.CrawlerEntity.Configuration;
/// <summary>
/// 爬取配置
/// </summary>
public class CrawlConfiguration
{
    /// <summary>
    /// 最大并发任务数，默认值为10
    /// </summary>
    public int MaxConcurrentTasks { get; set; } = 10;
    /// <summary>
    /// 最大深度，默认值为3
    /// </summary>
    public int MaxDepth { get; set; } = 3;
    /// <summary>
    /// 请求延迟，默认值为500毫秒
    /// </summary>
    public TimeSpan RequestDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    /// <summary>
    /// 最大页面数，默认值为1000
    /// </summary>
    public int MaxPages { get; set; } = 1000;
    /// <summary>
    /// 允许的域名列表，默认值为空数组
    /// </summary>
    public string[] AllowedDomains { get; set; } = [];
    /// <summary>
    /// 阻塞的URL模式列表，默认值为空数组
    /// </summary>
    public string[] BlockedPatterns { get; set; } = [];
    /// <summary>
    /// 是否尊重robots.txt文件，默认值为true
    /// </summary>
    public bool RespectRobotsTxt { get; set; } = true;

    /// <summary>
    /// 是否遵守 robots.txt 里的 <c>Crawl-delay</c>（站点声明的两次请求最小间隔），默认开启.
    /// </summary>
    /// <remarks>
    /// 开启后该域名的最小间隔取 <see cref="RequestDelay"/> 与站点声明值的较大者——站点说"别快过 5 秒"
    /// 而配置写 0 时，按 5 秒走。关掉等于无视站点声明的节奏，只有在自己已经把
    /// <see cref="RequestDelay"/> 调到足够慢时才该这么做。
    /// </remarks>
    public bool RespectCrawlDelay { get; set; } = true;

    /// <summary>
    /// 是否对"上次成功抓到过"的地址发条件请求（<c>If-None-Match</c> / <c>If-Modified-Since</c>），默认开启.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 开启后，服务端回 304 时这一页不下载正文、不解析、不重写存储，只刷新"已确认"时间。
    /// 定时重抓整站是最常见的用法，关掉它等于每次都把没变的页面重新走一遍全链路。
    /// </para>
    /// <para>
    /// 只在"上次成功、内容完整、且拿到了 ETag 或 Last-Modified"时才发条件头；其余情况一律全量抓。
    /// 无头渲染路径不受影响（那里的内容可能来自 JS/接口，HTML 的 304 不能代表渲染结果没变）。
    /// </para>
    /// </remarks>
    public bool ConditionalRequests { get; set; } = true;
    /// <summary>
    /// 是否遵循重定向，默认值为true
    /// </summary>
    public bool FollowRedirects { get; set; } = true;
    /// <summary>
    /// 请求超时时间，默认值为30秒
    /// </summary>
    public int TimeoutSeconds { get; set; } = 30;

    // 存储配置
    /// <summary>
    /// 存储类型，默认值为"FileSystem"
    /// </summary>
    public StorageType StorageType { get; set; } = StorageType.FileSystem;
    /// <summary>
    /// 连接字符串，用于数据库存储
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;
    /// <summary>
    /// 输出目录，用于文件系统存储
    /// </summary>
    public string OutputDirectory { get; set; } = "crawled_data";
    /// <summary>
    /// 种子URL列表，用于开始爬取
    /// </summary>
    public List<string> SeedUrls { get; set; } = [];
}