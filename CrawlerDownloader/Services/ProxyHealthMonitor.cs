// CrawlerDownloader/Services/ProxyHealthMonitor.cs
namespace CrawlerFramework.CrawlerDownloader.Services;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>
/// 代理健康巡检：按 <c>testIntervalMinutes</c> 定期探测代理池，成功即复活被自动禁用的代理.
/// </summary>
/// <remarks>
/// <para>
/// 放在库里而不是直接写成 ASP.NET 的 BackgroundService：巡检的规则（什么时候跳过、复活怎么算、
/// 报告长什么样）是必须能被单测钉住的，宿主那层只该负责"到点了调用一次"。
/// </para>
/// <para>
/// 三道"不跑"的理由都必须是可读的，而不是静默什么都不做：
/// 代理没启用 / 没配探测 URL / 上一轮还在跑。前两条会写进 <see cref="SkipReason"/>，
/// <c>/status</c> 与 <c>/proxies</c> 直接把它回给调用方——"巡检没开"和"巡检开了但没说话"是两件事。
/// </para>
/// </remarks>
public sealed class ProxyHealthMonitor
{
    /// <summary>
    /// 配置里给的最小间隔（分钟）；小于它按它算，避免把巡检配成压测.
    /// </summary>
    public const int MinIntervalMinutes = 1;

    /// <summary>
    /// 配置里给的最大间隔（分钟）.
    /// </summary>
    public const int MaxIntervalMinutes = 1440;

    private readonly ProxyManager manager;
    private readonly ILogger? logger;
    private int running;

    /// <summary>
    /// 初始化 <see cref="ProxyHealthMonitor"/> 类的新实例.
    /// </summary>
    /// <param name="manager">代理管理器.</param>
    /// <param name="logger">日志.</param>
    public ProxyHealthMonitor(ProxyManager manager, ILogger? logger = null)
    {
        this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        this.logger = logger;
    }

    /// <summary>
    /// Gets a value indicating whether 当前配置下巡检会不会真的跑.
    /// </summary>
    public bool Enabled { get; private set; }

    /// <summary>
    /// Gets 巡检间隔；未启用时为 <see cref="TimeSpan.Zero"/>.
    /// </summary>
    public TimeSpan Interval { get; private set; } = TimeSpan.Zero;

    /// <summary>
    /// Gets 探测 URL.
    /// </summary>
    public string TestUrl { get; private set; } = string.Empty;

    /// <summary>
    /// Gets 单个代理的探测超时（秒）.
    /// </summary>
    public int TimeoutSeconds { get; private set; } = 8;

    /// <summary>
    /// Gets 当前不跑的原因；正常启用时为空串.
    /// </summary>
    public string SkipReason { get; private set; } = "尚未按配置初始化";

    /// <summary>
    /// Gets 已完成的探测轮次（含手动探测）.
    /// </summary>
    public int RunCount { get; private set; }

    /// <summary>
    /// Gets 上一轮开始时间（UTC）.
    /// </summary>
    public DateTime? LastRunAt { get; private set; }

    /// <summary>
    /// Gets 上一轮耗时（毫秒）.
    /// </summary>
    public double? LastDurationMs { get; private set; }

    /// <summary>
    /// Gets 上一轮报告.
    /// </summary>
    public ProxyHealthReport? LastReport { get; private set; }

    /// <summary>
    /// Gets 下一轮预计时间（UTC）；未启用为 null.
    /// </summary>
    public DateTime? NextRunAt => this.Enabled && this.LastRunAt.HasValue
        ? this.LastRunAt.Value + this.Interval
        : null;

    /// <summary>
    /// Gets a value indicating whether 现在有一轮在跑.
    /// </summary>
    public bool IsRunning => Volatile.Read(ref this.running) == 1;

    /// <summary>
    /// 按配置收敛巡检参数（可反复调用；宿主每轮都读一次配置，改了就下一轮生效）.
    /// </summary>
    /// <param name="proxyEnabled">代理是否启用（crawlerConfig:Proxy:enabled）.</param>
    /// <param name="testUrl">探测 URL；空表示不探测.</param>
    /// <param name="intervalMinutes">间隔分钟；&lt;=0 表示关掉巡检.</param>
    /// <param name="timeoutSeconds">单个代理超时秒数.</param>
    public void Configure(bool proxyEnabled, string? testUrl, int intervalMinutes, int timeoutSeconds)
    {
        this.TestUrl = testUrl?.Trim() ?? string.Empty;
        this.TimeoutSeconds = Math.Clamp(timeoutSeconds <= 0 ? 8 : timeoutSeconds, 1, 120);

        if (!proxyEnabled)
        {
            this.Enabled = false;
            this.Interval = TimeSpan.Zero;
            this.SkipReason = "代理未启用（crawlerConfig:Proxy:enabled=false），不做巡检";
            return;
        }

        if (intervalMinutes <= 0)
        {
            this.Enabled = false;
            this.Interval = TimeSpan.Zero;
            this.SkipReason = "testIntervalMinutes<=0，巡检关闭";
            return;
        }

        if (string.IsNullOrEmpty(this.TestUrl))
        {
            this.Enabled = false;
            this.Interval = TimeSpan.FromMinutes(Math.Clamp(intervalMinutes, MinIntervalMinutes, MaxIntervalMinutes));
            this.SkipReason = "没有探测 URL（crawlerConfig:Proxy:testUrl 为空；刻意不内置默认值，默认 google 在国内永远失败会把好代理判成坏代理）";
            return;
        }

        this.Enabled = true;
        this.Interval = TimeSpan.FromMinutes(Math.Clamp(intervalMinutes, MinIntervalMinutes, MaxIntervalMinutes));
        this.SkipReason = string.Empty;
    }

    /// <summary>
    /// 跑一轮巡检；不满足条件时返回 null 并写 <see cref="SkipReason"/>.
    /// </summary>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>本轮报告；跳过时为 null.</returns>
    public async Task<ProxyHealthReport?> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!this.Enabled)
        {
            // 跳过不是错误：默认配置（enabled=false / testUrl 空）本来就该跳过，只留一条 Debug
            this.logger?.LogDebug("代理健康巡检跳过：{Reason}", this.SkipReason);
            return null;
        }

        if (Interlocked.CompareExchange(ref this.running, 1, 0) != 0)
        {
            this.SkipReason = "上一轮巡检还没结束";
            this.logger?.LogDebug("代理健康巡检跳过：上一轮还在跑");
            return null;
        }

        try
        {
            if (this.manager.GetAllProxies().Count == 0)
            {
                this.SkipReason = "代理列表为空（crawlerConfig:Proxy:proxyUrls 没填或没解析出来）";
                this.logger?.LogDebug("代理健康巡检跳过：{Reason}", this.SkipReason);
                return null;
            }

            var report = await this.manager
                .HealthCheckAsync(this.TestUrl, this.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);

            this.NoteReport(report);
            return report;
        }
        finally
        {
            Volatile.Write(ref this.running, 0);
        }
    }

    /// <summary>
    /// 记录一份"不是巡检发的"探测报告（手动 <c>POST /proxies/test</c> 用），
    /// 免得 /status 里显示的还是几小时前那轮.
    /// </summary>
    /// <param name="report">报告.</param>
    public void NoteReport(ProxyHealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        this.LastRunAt = report.StartedAt;
        this.LastDurationMs = report.DurationMs;
        this.LastReport = report;
        this.RunCount++;
        this.SkipReason = string.Empty;
    }
}
