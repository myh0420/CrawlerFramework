// <copyright file="ProxyHealthHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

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

            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
