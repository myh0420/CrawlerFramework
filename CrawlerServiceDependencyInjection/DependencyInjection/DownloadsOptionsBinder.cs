namespace CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;

using System.Globalization;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerDownloader;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// 把 <c>crawlerConfig:Downloads</c> 读到下载器上.
/// </summary>
/// <remarks>
/// 走 IConfiguration 而不是 IConfigService：下载器单例的工厂往往早于配置服务初始化，
/// 与 requestDelay 踩过的是同一个坑（那时读到的只是类型默认值）。
/// 配置缺失时保持下载器的库内默认值，不改行为。
/// 读取用手工解析而不是 Bind()：这个项目没有引 Configuration.Binder，
/// 而且手工解析能把"写错的数字"降级成默认值而不是抛异常。
/// </remarks>
public static class DownloadsOptionsBinder
{
    /// <summary>
    /// 配置节名，相对 crawlerConfig.
    /// </summary>
    public const string SectionName = "Downloads";

    /// <summary>
    /// 读取并收敛配置；没有配置节时返回 null，表示"不覆盖默认值".
    /// </summary>
    /// <param name="section">crawlerConfig:Downloads 配置节.</param>
    /// <returns>收敛后的配置，缺失时 null.</returns>
    public static DownloadsConfig? Read(IConfigurationSection? section)
    {
        if (section == null || !section.Exists())
        {
            return null;
        }

        var fallback = new DownloadsConfig();
        var config = new DownloadsConfig
        {
            MaxContentBytes = ReadPositiveLong(section["maxContentBytes"], fallback.MaxContentBytes),
            MaxInlineBytes = ReadNonNegativeLong(section["maxInlineBytes"], fallback.MaxInlineBytes),
            MaxFileBytes = ReadPositiveLong(section["maxFileBytes"], fallback.MaxFileBytes),
            IncludeRawData = ReadBool(section["includeRawData"], fallback.IncludeRawData),
            PartialRetentionHours = (int)Math.Clamp(
                ReadPositiveLong(section["partialRetentionHours"], fallback.PartialRetentionHours),
                1,
                24 * 365),
        };

        return config;
    }

    /// <summary>
    /// 把配置应用到下载器上.
    /// </summary>
    /// <param name="downloader">下载器.</param>
    /// <param name="config">配置，null 时不动.</param>
    public static void Apply(AdvancedDownloader downloader, DownloadsConfig? config)
    {
        if (config == null)
        {
            return;
        }

        downloader.MaxContentBytes = config.MaxContentBytes;
        downloader.MaxInlineBytes = config.MaxInlineBytes;
        downloader.MaxFileBytes = config.MaxFileBytes;
        downloader.IncludeRawData = config.IncludeRawData;
        downloader.PartialRetention = TimeSpan.FromHours(config.PartialRetentionHours);
    }

    /// <summary>
    /// 记一条启动日志，把实际生效的体积上限写清楚.
    /// </summary>
    /// <param name="logger">日志.</param>
    /// <param name="downloader">下载器.</param>
    public static void LogEffective(ILogger? logger, AdvancedDownloader downloader)
    {
        logger?.LogInformation(
            "下载上限：正文 {MaxContent}KB / 内联 RawData {MaxInline}KB / 单文件 {MaxFile}KB，RawData {RawState}",
            downloader.MaxContentBytes / 1024,
            downloader.MaxInlineBytes / 1024,
            downloader.MaxFileBytes / 1024,
            downloader.IncludeRawData ? "保留" : "不保留（只存 Content，要原始字节就把 Downloads:includeRawData 设成 true）");
    }

    /// <summary>
    /// 读正整数字节数，缺失或非法时用缺省值.
    /// </summary>
    private static long ReadPositiveLong(string? raw, long fallback)
    {
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
    }

    /// <summary>
    /// 读非负整数字节数：0 是"全部落盘"的合法写法.
    /// </summary>
    private static long ReadNonNegativeLong(string? raw, long fallback)
    {
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value
            : fallback;
    }

    /// <summary>
    /// 读布尔值，缺失或非法时用缺省值.
    /// </summary>
    private static bool ReadBool(string? raw, bool fallback)
    {
        return bool.TryParse(raw, out var value) ? value : fallback;
    }
}