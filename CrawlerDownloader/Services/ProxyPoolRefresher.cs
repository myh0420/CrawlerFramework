// CrawlerDownloader/Services/ProxyPoolRefresher.cs

namespace CrawlerFramework.CrawlerDownloader.Services;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>
/// 供应商列表的续期规则：什么时候拉、拉到什么算数、失败怎么办.
/// </summary>
/// <remarks>
/// <para>
/// 与 <see cref="ProxyHealthMonitor"/> 分工一致：宿主只负责"到点"，规则都在这里（有单测）。
/// </para>
/// <para>
/// 三条不能破的边界：
/// </para>
/// <list type="number">
/// <item><description>
/// **失败绝不动池子**：供应商挂了就继续用上一批，代理池不能因为拉列表失败而变空
/// （那会让所有请求一起 fail-closed 停摆）。
/// </description></item>
/// <item><description>
/// **空列表等于失败**：供应商返回 0 个，可能是配额用完、Key 过期、或者账号被停，
/// 这种时候清空池子和"自毁"没区别。要求至少 1 个才应用。
/// </description></item>
/// <item><description>
/// **不覆盖静态列表**：<c>proxyUrls</c> 里手填的代理永远保留，供应商只管自己那一份，
/// 用差集续期而不是整池替换。
/// </description></item>
/// </list>
/// <para>
/// 到期时间不解析：各家字段名、时区、语义都不一样，猜错就是"提前把好代理删了"。
/// 用"定期重拉 + 与上一批做差集"达到同样效果，且不依赖任何供应商私有格式。
/// </para>
/// </remarks>
public sealed class ProxyPoolRefresher
{
    /// <summary>
    /// 刷新间隔上限（分钟）：一天一次已经足够，再长等于没有续期.
    /// </summary>
    public const int MaxRefreshMinutes = 1440;

    private readonly ProxyManager proxyManager;

    private readonly ProxySupplierClient client;

    private readonly ILogger? logger;

    private readonly Func<string, string?>? environmentReader;

    private string supplierUrl = string.Empty;
    private string apiKeyVariable = CrawlerEntity.Configuration.ProxyConfig.DefaultSupplierApiKeyVariable;
    private int timeoutSeconds = 15;
    private string[] allowedHosts = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="ProxyPoolRefresher"/> class.
    /// </summary>
    /// <param name="proxyManager">代理管理器.</param>
    /// <param name="client">供应商客户端.</param>
    /// <param name="logger">日志（可空）.</param>
    /// <param name="environmentReader">环境变量读取器（测试用；为空则读进程环境）.</param>
    public ProxyPoolRefresher(
        ProxyManager proxyManager,
        ProxySupplierClient client,
        ILogger? logger = null,
        Func<string, string?>? environmentReader = null)
    {
        this.proxyManager = proxyManager ?? throw new ArgumentNullException(nameof(proxyManager));
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.logger = logger;
        this.environmentReader = environmentReader;
    }

    /// <summary>
    /// Gets a value indicating whether 是否已启用（配了地址且间隔 &gt; 0）.
    /// </summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(this.supplierUrl) && this.IntervalMinutes > 0;

    /// <summary>
    /// Gets 刷新间隔（分钟）；0 表示关闭.
    /// </summary>
    public int IntervalMinutes { get; private set; }

    /// <summary>
    /// Gets 上次尝试时间（UTC）.
    /// </summary>
    public DateTime? LastAttemptAt { get; private set; }

    /// <summary>
    /// Gets 上次成功时间（UTC）.
    /// </summary>
    public DateTime? LastSuccessAt { get; private set; }

    /// <summary>
    /// Gets 上次失败原因；成功或未跑过为 null.
    /// </summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Gets 上次成功时供应商下发的地址数.
    /// </summary>
    public int LastFetchedCount { get; private set; }

    /// <summary>
    /// Gets 上次拉取实际跟随的重定向次数.
    /// </summary>
    /// <remarks>
    /// 跟随是自己做的（每跳重新校验协议与白名单）；这个数字是"供应商换了域名/换了路径"的早期信号。
    /// </remarks>
    public int LastRedirects { get; private set; }

    /// <summary>
    /// Gets 上一轮实际连过的 IP（空表示没连上，或用的是自定义 handler）.
    /// </summary>
    /// <remarks>
    /// 这是"连到了哪"而不是"DNS 说了什么"：通配白名单的地址校验就是拿它判的，
    /// 排查"域名指向内网"时第一眼要看的就是这个值。
    /// </remarks>
    public IReadOnlyList<string> LastAddresses { get; private set; } = [];

    /// <summary>
    /// Gets 上次成功时池子的对齐结果.
    /// </summary>
    public ProxyPoolSyncResult? LastApplied { get; private set; }

    /// <summary>
    /// Gets 已跑轮数.
    /// </summary>
    public int RunCount { get; private set; }

    /// <summary>
    /// Gets 成功轮数.
    /// </summary>
    public int SuccessCount { get; private set; }

    /// <summary>
    /// Gets 失败轮数.
    /// </summary>
    public int FailureCount { get; private set; }

    /// <summary>
    /// Gets a value indicating whether 本轮没跑的原因（空串表示正常）；用来区分"关了"和"跑了但跳过".
    /// </summary>
    public string SkipReason { get; private set; } = "未配置供应商地址";

    /// <summary>
    /// Gets 供应商地址（去掉 query/fragment，避免把 token 回显到接口和日志里）.
    /// </summary>
    public string MaskedSupplierUrl { get; private set; } = string.Empty;

    /// <summary>
    /// Gets a value indicating whether 期望的 API Key 环境变量是否为空（没配就等于没鉴权）.
    /// </summary>
    public bool ApiKeyVariableEmpty => string.IsNullOrWhiteSpace(this.apiKeyVariable);

    /// <summary>
    /// Gets 当前使用的 API Key 环境变量名.
    /// </summary>
    public string ApiKeyVariable => this.apiKeyVariable;

    /// <summary>
    /// Gets 生效的主机白名单（已规范化）；空数组表示"只校验协议，不限制主机".
    /// </summary>
    public IReadOnlyList<string> AllowedHosts => this.allowedHosts;

    /// <summary>
    /// Gets a value indicating whether 是否启用了主机白名单（false 表示内网地址目前挡不住）.
    /// </summary>
    public bool AllowlistEnforced => this.allowedHosts.Length > 0;

    /// <summary>
    /// 读取并收敛配置（每次调用都幂等）.
    /// </summary>
    /// <param name="url">供应商地址.</param>
    /// <param name="apiKeyVariable">API Key 所在环境变量名.</param>
    /// <param name="refreshMinutes">刷新间隔（分钟，0 = 关闭）.</param>
    /// <param name="timeout">拉取超时（秒）.</param>
    /// <param name="allowedHosts">允许访问的主机白名单（空 = 不限制主机）.</param>
    public void Configure(
        string? url,
        string? apiKeyVariable,
        int refreshMinutes,
        int timeout,
        IEnumerable<string>? allowedHosts = null)
    {
        this.supplierUrl = url?.Trim() ?? string.Empty;
        this.MaskedSupplierUrl = Mask(this.supplierUrl);

        this.apiKeyVariable = string.IsNullOrWhiteSpace(apiKeyVariable)
            ? CrawlerEntity.Configuration.ProxyConfig.DefaultSupplierApiKeyVariable
            : apiKeyVariable.Trim();

        // 负数按"关闭"处理，不能变成"非法即默认 30"把它偷偷打开
        this.IntervalMinutes = refreshMinutes <= 0
            ? 0
            : Math.Clamp(refreshMinutes, 1, MaxRefreshMinutes);

        this.timeoutSeconds = Math.Clamp(timeout, 1, 120);

        // 非法条目在这里丢弃（校验器已经会拦，这里再守一次）：
        // 白名单里混进一条写错的，不能把整条白名单变成"什么都不许"
        var normalized = new List<string>();
        foreach (var host in allowedHosts ?? [])
        {
            if (ProxySupplierClient.TryNormalizeAllowedHost(host, out var value) && !normalized.Contains(value))
            {
                normalized.Add(value);
            }
        }

        this.allowedHosts = [.. normalized];

        this.SkipReason = string.IsNullOrEmpty(this.supplierUrl)
            ? "未配置供应商地址"
            : this.IntervalMinutes == 0
                ? "供应商刷新间隔为 0（关闭）"
                : string.Empty;
    }

    /// <summary>
    /// 跑一轮拉取 + 续期.
    /// </summary>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>本轮结果.</returns>
    public async Task<ProxySupplierRefreshResult> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!this.Enabled)
        {
            return new ProxySupplierRefreshResult
            {
                Skipped = true,
                Error = this.SkipReason,
            };
        }

        this.RunCount++;
        this.LastAttemptAt = DateTime.UtcNow;

        var apiKey = this.environmentReader != null
            ? this.environmentReader(this.apiKeyVariable)
            : Environment.GetEnvironmentVariable(this.apiKeyVariable);

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            // 不阻断：有的供应商列表是公开的。缺 Key 只是让 401 更可能，先如实记一条
            this.logger?.LogDebug(
                "代理供应商未配置 API Key（环境变量 {Variable} 为空），按无鉴权拉取",
                this.apiKeyVariable);
        }

        var fetch = await this.client
            .FetchAsync(this.supplierUrl, apiKey, this.timeoutSeconds, cancellationToken, this.allowedHosts)
            .ConfigureAwait(false);

        this.LastRedirects = fetch.Redirects;
        this.LastAddresses = fetch.ResolvedAddresses;

        if (!fetch.Success)
        {
            return this.Fail(fetch.Error ?? "拉取失败", fetch.ResolvedAddresses);
        }

        if (fetch.Entries.Count == 0)
        {
            return this.Fail("供应商返回 0 个可用代理（配额/鉴权/格式问题都可能），池子保持不变", fetch.ResolvedAddresses);
        }

        var applied = this.proxyManager.ApplySupplierProxies(fetch.Entries);

        this.LastFetchedCount = fetch.Entries.Count;
        this.LastApplied = applied;
        this.LastSuccessAt = DateTime.UtcNow;
        this.LastError = null;
        this.SuccessCount++;

        this.logger?.LogInformation(
            "代理供应商续期完成：下发 {Count} 个（拒 {Rejected}），池子新增 {Added}/移除 {Removed}/保留 {Kept}，共 {Total}",
            fetch.Entries.Count,
            fetch.Rejected,
            applied.Added,
            applied.Removed,
            applied.Kept,
            applied.Total);

        return new ProxySupplierRefreshResult
        {
            Success = true,
            Applied = applied,
            FetchedCount = fetch.Entries.Count,
            Rejected = fetch.Rejected,
            Addresses = fetch.ResolvedAddresses,
            FetchedAtUtc = fetch.FetchedAtUtc,
        };
    }

    private ProxySupplierRefreshResult Fail(string error, IReadOnlyList<string>? addresses = null)
    {
        this.FailureCount++;
        this.LastError = error;
        this.logger?.LogWarning("代理供应商续期失败（池子保持原样）：{Error}", error);

        return new ProxySupplierRefreshResult
        {
            Success = false,
            Error = error,
            Addresses = addresses ?? [],
        };
    }

    private static string Mask(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var path = uri.AbsolutePath.Length > 0 ? uri.AbsolutePath : "/";
        return $"{uri.Scheme}://{uri.Authority}{path}";
    }
}

/// <summary>
/// 一轮供应商续期的结果.
/// </summary>
public sealed class ProxySupplierRefreshResult
{
    /// <summary>
    /// Gets or sets a value indicating whether 本轮是否被跳过（未启用）.
    /// </summary>
    public bool Skipped { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 本轮是否成功应用.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Gets or sets 失败原因；成功为 null.
    /// </summary>
    public string? Error { get; set; }

    /// <summary>
    /// Gets or sets 供应商下发的地址数.
    /// </summary>
    public int FetchedCount { get; set; }

    /// <summary>
    /// Gets or sets 被拒的候选数.
    /// </summary>
    public int Rejected { get; set; }

    /// <summary>
    /// Gets or sets 本轮实际连过的 IP.
    /// </summary>
    public IReadOnlyList<string> Addresses { get; set; } = [];
    /// <summary>
    /// Gets or sets 池子对齐结果.
    /// </summary>
    public ProxyPoolSyncResult? Applied { get; set; }

    /// <summary>
    /// Gets or sets 拉取时刻（UTC）.
    /// </summary>
    public DateTime FetchedAtUtc { get; set; }
}
