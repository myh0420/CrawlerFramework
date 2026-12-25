// <copyright file="ProxySupplierHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerDownloader.Services;
using Microsoft.Extensions.Configuration;
using System.Linq;

/// <summary>
/// 代理供应商列表续期的宿主：到点调用一次 <see cref="ProxyPoolRefresher.RunOnceAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// 单独一个宿主而不是塞进 <see cref="ProxyHealthHostedService"/>：巡检间隔是"半小时一次"这种量级，
/// 供应商列表的续期可能是"5 分钟一次"，共用一个循环会被长的那个拖死。
/// </para>
/// <para>
/// 每轮重读 <c>crawlerConfig:Proxy</c>：改 <c>supplierUrl</c> / <c>supplierRefreshMinutes</c> 不用重启。
/// 启动后立刻拉一次：冷启动时池子最需要内容。
/// </para>
/// </remarks>
public sealed class ProxySupplierHostedService : BackgroundService
{
    /// <summary>
    /// 配置节路径.
    /// </summary>
    public const string ConfigSectionPath = "crawlerConfig:Proxy";

    /// <summary>
    /// 未启用时的兜底等待：不忙等，也不让循环退出（配置可能在运行期被改开）.
    /// </summary>
    private static readonly TimeSpan DisabledPollInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 等待下一轮期间重读续期计划的粒度.
    /// </summary>
    /// <remarks>
    /// 改 <c>supplierRefreshMinutes</c> / <c>supplierUrl</c> 后原来要等满旧周期才生效。
    /// 按 30 秒切片重读，最坏延迟 30 秒，代价是一次内存里的配置读。
    /// </remarks>
    private static readonly TimeSpan ConfigWatchSlice = TimeSpan.FromSeconds(30);

    private readonly ProxyPoolRefresher refresher;

    private readonly IConfiguration configuration;

    private readonly ILogger<ProxySupplierHostedService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProxySupplierHostedService"/> class.
    /// </summary>
    /// <param name="refresher">续期器.</param>
    /// <param name="configuration">应用配置.</param>
    /// <param name="logger">日志.</param>
    public ProxySupplierHostedService(
        ProxyPoolRefresher refresher,
        IConfiguration configuration,
        ILogger<ProxySupplierHostedService> logger)
    {
        this.refresher = refresher;
        this.configuration = configuration;
        this.logger = logger;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var section = this.configuration.GetSection(ConfigSectionPath);
                this.refresher.Configure(
                    section["supplierUrl"],
                    section["supplierApiKeyVariable"],
                    ReadInt(section["supplierRefreshMinutes"], 0),
                    ReadInt(section["supplierTimeoutSeconds"], 15),
                    section.GetSection("supplierAllowedHosts").GetChildren()
                        .Select(child => child.Value ?? string.Empty)
                        .Where(value => !string.IsNullOrWhiteSpace(value)));

                if (this.refresher.Enabled)
                {
                    await this.refresher.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                    delay = TimeSpan.FromMinutes(this.refresher.IntervalMinutes);
                }
                else
                {
                    this.logger.LogDebug("代理供应商续期未启用：{Reason}", this.refresher.SkipReason);
                    delay = DisabledPollInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 续期炸了不能把宿主带走：池子里还是上一批代理，抓取照跑
                this.logger.LogError(ex, "代理供应商续期失败（下一轮继续）");
                delay = DisabledPollInterval;
            }

            // 等下一轮，期间盯着续期计划有没有被改：改了就提前结束等待，回循环顶部用新配置重跑，
            // 而不是继续睡满旧周期（这正是"改了 supplierRefreshMinutes 却没反应"的来源）
            if (!await ConfigWatchDelay.WaitAsync(
                delay,
                this.ReadSchedule(),
                this.ReadSchedule,
                ConfigWatchSlice,
                stoppingToken,
                (old, current) => this.logger.LogInformation(
                    "代理供应商续期计划已变更（enabled {OldEnabled}→{NewEnabled}，间隔 {OldMinutes}→{NewMinutes} 分钟），不等满旧周期，立即重新排程",
                    old.Enabled,
                    current.Enabled,
                    old.Minutes,
                    current.Minutes)).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    private static int ReadInt(string? raw, int fallback)
    {
        return int.TryParse(raw, out var value) ? value : fallback;
    }

    /// <summary>
    /// 读当前续期计划（只看"是否启用"与间隔分钟数，与 <c>ProxyPoolRefresher.Enabled</c> 的判定一致）.
    /// </summary>
    /// <returns>是否启用与间隔分钟数.</returns>
    private (bool Enabled, int Minutes) ReadSchedule()
    {
        var section = this.configuration.GetSection(ConfigSectionPath);
        var minutes = ReadInt(section["supplierRefreshMinutes"], 0);
        var hasUrl = !string.IsNullOrWhiteSpace(section["supplierUrl"]);
        return (hasUrl && minutes > 0, minutes);
    }
}