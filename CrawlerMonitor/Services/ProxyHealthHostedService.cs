// <copyright file="ProxyHealthHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 代理健康巡检的宿主：到点调用一次 <see cref="ProxyHealthMonitor.RunOnceAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// 这里只负责三件宿主该做的事：读配置、到点、兜住异常。规则（何时跳过、复活怎么算）全在
/// <see cref="ProxyHealthMonitor"/> 里，那部分有单测。
/// </para>
/// <para>
/// 每轮都重读一次 <c>crawlerConfig:Proxy</c>：改 <c>testIntervalMinutes</c> / <c>testUrl</c> /
/// <c>proxyUrls</c> 以后不用重启，下一轮就按新值跑（列表没变时不重建池子，见
/// <see cref="ProxyOptionsBinder.ApplyToManager"/>）。
/// </para>
/// <para>
/// 启动后立刻跑一轮：代理池刚起来时最需要知道"现在有几个能用"，
/// 而默认的 30 分钟间隔意味着不主动跑就要等半小时才第一次知道。
/// </para>
/// </remarks>
public sealed class ProxyHealthHostedService : BackgroundService
{
    /// <summary>
    /// 配置节路径.
    /// </summary>
    public const string ConfigSectionPath = "crawlerConfig:Proxy";

    /// <summary>
    /// 巡检关闭时的兜底等待：不忙等，但也别让循环退出（配置可能在运行期被改开）.
    /// </summary>
    private static readonly TimeSpan DisabledPollInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 等待下一轮期间重读配置的粒度.
    /// </summary>
    /// <remarks>
    /// 原来这里是 <c>Task.Delay(interval)</c> 一觉睡到底：把 <c>testIntervalMinutes</c> 从 30 改成 1，
    /// 仍要等满 30 分钟才用上新值 —— 配置热重载生效了，观察到的却是"改了没用"。
    /// 按 30 秒切片重读，最坏延迟 30 秒，代价是一次内存里的 JSON 读。
    /// </remarks>
    private static readonly TimeSpan ConfigWatchSlice = TimeSpan.FromSeconds(30);

    private readonly ProxyManager proxyManager;
    private readonly ProxyHealthMonitor healthMonitor;
    private readonly IConfiguration configuration;
    private readonly ILogger<ProxyHealthHostedService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProxyHealthHostedService"/> class.
    /// </summary>
    /// <param name="proxyManager">代理管理器.</param>
    /// <param name="healthMonitor">巡检器.</param>
    /// <param name="configuration">应用配置.</param>
    /// <param name="logger">日志.</param>
    public ProxyHealthHostedService(
        ProxyManager proxyManager,
        ProxyHealthMonitor healthMonitor,
        IConfiguration configuration,
        ILogger<ProxyHealthHostedService> logger)
    {
        this.proxyManager = proxyManager;
        this.healthMonitor = healthMonitor;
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
                var options = ProxyOptionsBinder.Read(this.configuration.GetSection(ConfigSectionPath));
                ProxyOptionsBinder.ApplyToManager(this.proxyManager, options);

                this.healthMonitor.Configure(
                    options?.Enabled ?? false,
                    options?.TestUrl,
                    options?.TestIntervalMinutes ?? 0,
                    options?.TestTimeoutSeconds ?? 8);

                if (this.healthMonitor.Enabled)
                {
                    await this.healthMonitor.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    this.logger.LogDebug("代理健康巡检未启用：{Reason}", this.healthMonitor.SkipReason);
                }

                delay = this.healthMonitor.Interval > TimeSpan.Zero
                    ? this.healthMonitor.Interval
                    : DisabledPollInterval;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 巡检炸了不能把宿主带走：代理池还是那个池子，抓取照跑
                this.logger.LogError(ex, "代理健康巡检失败（下一轮继续）");
                delay = DisabledPollInterval;
            }

            if (!await this.WaitForNextRoundAsync(delay, stoppingToken).ConfigureAwait(false))
            {
                break;
            }
        }
    }

    /// <summary>
    /// 等下一轮，期间盯着巡检计划有没有被改.
    /// </summary>
    /// <param name="delay">本轮应等待的时长（来自当前配置的巡检周期）.</param>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>应继续循环为 <c>true</c>；收到停止信号为 <c>false</c>.</returns>
    private Task<bool> WaitForNextRoundAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        var watched = this.ReadSchedule();
        return ConfigWatchDelay.WaitAsync(
            delay,
            watched,
            this.ReadSchedule,
            ConfigWatchSlice,
            stoppingToken,
            (old, current) => this.logger.LogInformation(
                "代理巡检计划已变更（enabled {OldEnabled}→{NewEnabled}，间隔 {OldMinutes}→{NewMinutes} 分钟），不等满旧周期，立即重新排程",
                old.Enabled,
                current.Enabled,
                old.Minutes,
                current.Minutes));
    }

    /// <summary>
    /// 读当前巡检开关与周期（只看 appsettings，请求体不影响这里）.
    /// </summary>
    /// <returns>开关与分钟数.</returns>
    private (bool Enabled, int Minutes) ReadSchedule()
    {
        var options = ProxyOptionsBinder.Read(this.configuration.GetSection(ConfigSectionPath));
        return (options?.Enabled ?? false, options?.TestIntervalMinutes ?? 0);
    }
}