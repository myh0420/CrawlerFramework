namespace CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;

using System;
using System.Globalization;
using System.Linq;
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

            // 巡检间隔：写 0 / 负数就表示"关掉巡检"，不能用"非法即默认 30"把它偷偷打开
            TestIntervalMinutes = int.TryParse(section["testIntervalMinutes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var interval)
                ? interval
                : 30,

            // 复活迟滞：写 0 / 负数就按 1 处理（"至少一轮"），非法值才回落默认 2
            ReviveAfterSuccesses = int.TryParse(section["reviveAfterSuccesses"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var revive)
                ? Math.Clamp(revive, 1, ProxyManager.MaxReviveSuccesses)
                : ProxyManager.DefaultReviveSuccesses,

            // 供应商续期：地址空着就是不用供应商；间隔负数一律按"关闭"处理
            SupplierUrl = section["supplierUrl"]?.Trim() ?? string.Empty,
            SupplierApiKeyVariable = string.IsNullOrWhiteSpace(section["supplierApiKeyVariable"])
                ? ProxyConfig.DefaultSupplierApiKeyVariable
                : section["supplierApiKeyVariable"]!.Trim(),
            SupplierRefreshMinutes = int.TryParse(section["supplierRefreshMinutes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var supplierRefresh)
                ? Math.Clamp(supplierRefresh, 0, ProxyPoolRefresher.MaxRefreshMinutes)
                : 0,
            SupplierTimeoutSeconds = (int)Math.Clamp(ReadPositiveInt(section["supplierTimeoutSeconds"], 15), 1, 120),

            // 主机白名单：不做"非法即清空"——写错的条目留在 options 里由校验器报错，
            // 运行期 ProxyPoolRefresher 会自己丢掉解析不出的项，不会把整条白名单废掉
            SupplierAllowedHosts = ReadStringList(section.GetSection("supplierAllowedHosts")),
        };

        return options;
    }

    /// <summary>
    /// 只把配置应用到 <see cref="ProxyManager"/>（不碰下载器）.
    /// </summary>
    /// <remarks>
    /// 健康巡检每轮都读一次配置，所以这里必须是幂等的：地址列表没变就不重建池子——
    /// <see cref="ProxyManager.ReplaceProxies"/> 会清空成功/失败计数，每轮重建等于把
    /// 自动禁用判据和延迟样本一起抹零，"巡检"反而会让坏代理永远禁不掉。
    /// 地址变了也走 <see cref="ProxyManager.SyncProxies"/>：只增删差异项，没变的实例原样保留。
    /// 期望集合必须并上 <see cref="ProxyManager.SupplierAddresses"/>，否则供应商刚拉下来的代理
    /// 会在下一轮巡检里被"配置对齐"清掉。
    /// </remarks>
    /// <param name="manager">代理管理器.</param>
    /// <param name="options">配置，null 时不动.</param>
    /// <returns>池子里的代理数量.</returns>
    public static int ApplyToManager(ProxyManager manager, ProxyOptions? options)
    {
        ArgumentNullException.ThrowIfNull(manager);

        if (options == null)
        {
            return manager.GetAllProxies().Count;
        }

        manager.Strategy = MapStrategy(options.RotationStrategy);
        manager.ProxyUsageEnabled = options.Enabled;
        manager.AllowDirectFallback = options.AllowDirectFallback;
        manager.ReviveAfterSuccesses = Math.Clamp(options.ReviveAfterSuccesses, 1, ProxyManager.MaxReviveSuccesses);

        var configured = options.ProxyUrls
            .Select(ProxyManager.NormalizeProxyAddress)
            .Where(address => !string.IsNullOrEmpty(address))
            .Select(address => address!)
            .ToList();

        // 供应商下发的那一份必须留在期望集合里：它不属于配置文件，但确实该在池子里
        var desired = configured
            .Concat(manager.SupplierAddresses)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(address => address, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var current = manager.GetAllProxies()
            .Select(proxy => proxy.Address)
            .OrderBy(address => address, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!desired.SequenceEqual(current, StringComparer.OrdinalIgnoreCase))
        {
            // 比对用归一化地址，重建时给原始字符串：SyncProxies 自己会解析，
            // 传归一化值会把 host:port:user:pass 里的凭据抹掉
            manager.SyncProxies(options.ProxyUrls.Concat(manager.SupplierAddresses));
        }

        return manager.GetAllProxies().Count;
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
            "代理配置：启用={Enabled}，地址={Count} 个，策略={Strategy}，代理不可用时={Policy}，探测 URL={TestUrl}，健康巡检={Interval}，复活门槛={Revive} 轮连续成功，供应商续期={Supplier}，供应商主机白名单={Allowlist}",
            options.Enabled,
            effectiveCount,
            options.RotationStrategy,
            options.AllowDirectFallback ? "直连" : "拒绝直连",
            string.IsNullOrEmpty(options.TestUrl) ? "未配置（不探测）" : options.TestUrl,
            options.TestIntervalMinutes <= 0 ? "关闭" : $"每 {options.TestIntervalMinutes} 分钟",
            Math.Clamp(options.ReviveAfterSuccesses, 1, ProxyManager.MaxReviveSuccesses),
            string.IsNullOrWhiteSpace(options.SupplierUrl)
                ? "未配置"
                : options.SupplierRefreshMinutes <= 0
                    ? "已配置地址但间隔为 0（关闭）"
                    : $"每 {options.SupplierRefreshMinutes} 分钟（Key 取环境变量 {options.SupplierApiKeyVariable}）",
            options.SupplierAllowedHosts.Count == 0
                ? "未配置（只校验协议，内网地址挡不住）"
                : string.Join(",", options.SupplierAllowedHosts));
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

    private static IReadOnlyList<string> ReadStringList(IConfigurationSection section)
    {
        var items = new List<string>();
        foreach (var child in section.GetChildren())
        {
            var value = child.Value?.Trim();
            if (!string.IsNullOrEmpty(value))
            {
                items.Add(value);
            }
        }

        return items;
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

    /// <summary>
    /// Gets or sets 健康巡检间隔（分钟）；&lt;=0 表示关掉巡检.
    /// </summary>
    public int TestIntervalMinutes { get; set; } = 30;

    /// <summary>
    /// Gets or sets 复活所需的连续探测成功轮数（基础值，clamp 到 1~5；越大越不容易抖动）.
    /// </summary>
    public int ReviveAfterSuccesses { get; set; } = ProxyManager.DefaultReviveSuccesses;

    /// <summary>
    /// Gets or sets 代理供应商拉取地址（空 = 不用供应商）.
    /// </summary>
    public string SupplierUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 存放供应商 API Key 的环境变量名.
    /// </summary>
    public string SupplierApiKeyVariable { get; set; } = ProxyConfig.DefaultSupplierApiKeyVariable;

    /// <summary>
    /// Gets or sets 供应商列表刷新间隔（分钟，0 = 关闭）.
    /// </summary>
    public int SupplierRefreshMinutes { get; set; }

    /// <summary>
    /// Gets or sets 供应商拉取超时（秒）.
    /// </summary>
    public int SupplierTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Gets or sets 允许拉取的供应商主机白名单（空 = 不限制主机，只校验协议）.
    /// </summary>
    public IReadOnlyList<string> SupplierAllowedHosts { get; set; } = [];
}
