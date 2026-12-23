namespace CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;

using System.Globalization;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// 把 <c>crawlerConfig:Proxy</c> 读到下载器上.
/// </summary>
/// <remarks>
/// <para>
/// 之前这条链路是断的：<c>AddCrawlerDownloader(useProxies: false)</c> 把开关硬编码成 false，
/// 即使 <c>crawlerConfig:proxy.enabled=true</c> + 填好 <c>proxyUrls</c>，也不会有一个请求走代理；
/// 配置校验器认、<c>POST /api/config</c> 回 200、文件里也改了值——只有实际行为不变。
/// 这跟"配置写路径必须真的生效"是同一类问题：能手改≠能生效。
/// </para>
/// <para>
/// 读取走 IConfiguration 而不是 IConfigService：下载器单例的工厂早于配置服务初始化。
/// 手工解析而不是 Bind()：写错的数字降级成默认值，不抛异常把整个启动带下去。
/// </para>
/// </remarks>
public static class ProxyOptionsBinder
{
    /// <summary>
    /// 配置节名，相对 crawlerConfig.
    /// </summary>
    public const string SectionName = "Proxy";

    /// <summary>
    /// 读取并收敛配置；没有配置节时返回 null，表示"不覆盖构造时的默认值".
    /// </summary>
    /// <param name="section">crawlerConfig:Proxy 配置节.</param>
    /// <returns>收敛后的配置，缺失时 null.</returns>
    public static ProxyOptions? Read(IConfigurationSection? section)
    {
        if (section == null || !section.Exists())
        {
            return null;
        }

        var urls = new List<string>();
        foreach (var child in section.GetSection("proxyUrls").GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value))
            {
                urls.Add(child.Value.Trim());
            }
        }

        // 也接受 proxyUrls 写成一行 "http://a:1;http://b:2"：JSON 里偶尔会这么写
        var inline = section["proxyUrls"];
        if (urls.Count == 0 && !string.IsNullOrWhiteSpace(inline))
        {
            urls.AddRange(inline
                .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var options = new ProxyOptions
        {
            Enabled = ReadBool(section["enabled"], false),
            ProxyUrls = urls,
            RotationStrategy = ReadRotation(section["rotationStrategy"]),
            AllowDirectFallback = ReadBool(section["allowDirectFallback"], false),
            TestUrl = section["testUrl"]?.Trim() ?? string.Empty,
            TestTimeoutSeconds = (int)Math.Clamp(ReadPositiveInt(section["testTimeoutSeconds"], 8), 1, 120),
        };

        return options;
    }

    /// <summary>
    /// 把配置应用到下载器与代理管理器上.
    /// </summary>
    /// <param name="downloader">下载器.</param>
    /// <param name="manager">代理管理器.</param>
    /// <param name="options">配置，null 时不动.</param>
    public static void Apply(AdvancedDownloader downloader, ProxyManager? manager, ProxyOptions? options)
    {
        if (options == null)
        {
            return;
        }

        if (manager != null)
        {
            manager.Strategy = MapStrategy(options.RotationStrategy);
        }

        downloader.ApplyProxyOptions(options.Enabled, options.ProxyUrls, options.AllowDirectFallback);
    }

    /// <summary>
    /// 配置项到选择策略的映射；<c>ByLatency</c> / <c>Sticky</c> 现在都是真实现，不再静默退化.
    /// </summary>
    /// <param name="strategy">配置里的策略.</param>
    /// <returns>代理管理器用的策略.</returns>
    public static ProxySelectionStrategy MapStrategy(ProxyRotationStrategy strategy)
    {
        return strategy switch
        {
            ProxyRotationStrategy.Random => ProxySelectionStrategy.Random,
            ProxyRotationStrategy.ByLatency => ProxySelectionStrategy.ByLatency,
            ProxyRotationStrategy.Sticky => ProxySelectionStrategy.Sticky,
            _ => ProxySelectionStrategy.RoundRobin,
        };
    }

    /// <summary>
    /// 记一条启动日志，把"到底有没有走代理、挂了怎么办"写清楚.
    /// </summary>
    /// <param name="logger">日志.</param>
    /// <param name="options">配置.</param>
    /// <param name="effectiveCount">实际生效的代理数量.</param>
    public static void LogEffective(ILogger? logger, ProxyOptions options, int effectiveCount)
    {
        if (logger == null)
        {
            return;
        }

        if (!options.Enabled)
        {
            logger.LogInformation("代理未启用（crawlerConfig:Proxy:enabled=false），全部请求直连");
            return;
        }

        logger.LogInformation(
            "代理配置：启用={Enabled}，地址={Count} 个，策略={Strategy}，代理不可用时={Policy}，探测 URL={TestUrl}",
            options.Enabled,
            effectiveCount,
            options.RotationStrategy,
            options.AllowDirectFallback ? "直连" : "拒绝直连",
            string.IsNullOrEmpty(options.TestUrl) ? "未配置（不探测）" : options.TestUrl);
    }

    private static bool ReadBool(string? raw, bool fallback)
    {
        return bool.TryParse(raw, out var value) ? value : fallback;
    }

    private static int ReadPositiveInt(string? raw, int fallback)
    {
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
    }

    private static ProxyRotationStrategy ReadRotation(string? raw)
    {
        return Enum.TryParse<ProxyRotationStrategy>(raw, ignoreCase: true, out var value)
            ? value
            : ProxyRotationStrategy.RoundRobin;
    }
}

/// <summary>
/// 收敛后的代理运行配置.
/// </summary>
public sealed class ProxyOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether 是否启用代理.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets 代理地址列表.
    /// </summary>
    public IReadOnlyList<string> ProxyUrls { get; set; } = [];

    /// <summary>
    /// Gets or sets 轮换策略.
    /// </summary>
    public ProxyRotationStrategy RotationStrategy { get; set; } = ProxyRotationStrategy.RoundRobin;

    /// <summary>
    /// Gets or sets a value indicating whether 代理不可用时放行直连.
    /// </summary>
    public bool AllowDirectFallback { get; set; }

    /// <summary>
    /// Gets or sets 探测 URL（空表示不探测）.
    /// </summary>
    public string TestUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 单项探测超时（秒）.
    /// </summary>
    public int TestTimeoutSeconds { get; set; } = 8;
}
