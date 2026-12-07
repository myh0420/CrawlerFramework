// CrawlerEntity/Configuration/DownloadsConfig.cs
namespace CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 下载层体积与原始字节策略.
/// </summary>
/// <remarks>
/// 这四个值以前是 <c>AdvancedDownloader</c> 上的硬编码属性，配置里改不到：
/// 想调正文上限、想让大页面早点落盘、想省掉 RawData 的重复存储，都只能改代码重编译。
/// 非正数一律按缺省值处理，避免一个 0 把正文上限变成"全截断"。
/// </remarks>
public class DownloadsConfig
{
    /// <summary>
    /// Gets or sets 文本类正文一次性读取的最大字节数（默认 8MB），超过后截断并置 IsTruncated.
    /// </summary>
    public long MaxContentBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>
    /// Gets or sets 允许直接放进 RawData 的最大字节数（默认 1MB），超过则字节落盘、库里只存路径.
    /// </summary>
    /// <remarks>
    /// 设成 0 表示"全部落盘"：正文仍交给解析器，但数据库里不再存第二份字节.
    /// </remarks>
    public long MaxInlineBytes { get; set; } = 1L * 1024 * 1024;

    /// <summary>
    /// Gets or sets 单个文件落盘的大小上限（默认 64MB），超过按 413 确定性失败.
    /// </summary>
    public long MaxFileBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// Gets or sets a value indicating whether 是否把正文原始字节一起写进 RawData（默认 false）.
    /// </summary>
    /// <remarks>
    /// 文本页面里 <c>Content</c>（解码后的字符串）和 RawData（原始字节）是同一份内容的两份表示。
    /// 默认不写：绝大多数抓取只要文本，而 RawData 会按页翻倍占空间，还会牵连 blobs 多存一份。
    /// 需要按原始字节重新解码（换字符集、查 BOM）、或要留可复核的抓取证据时，把
    /// <c>crawlerConfig:Downloads:includeRawData</c> 显式设成 true。
    /// 二进制内容不受影响：它们本来就直接落盘，不走 RawData.
    /// </remarks>
    public bool IncludeRawData { get; set; }

    /// <summary>
    /// Gets or sets 断点分片的保留时长（小时，默认 24），超期分片在初始化时回收.
    /// </summary>
    public int PartialRetentionHours { get; set; } = 24;
}