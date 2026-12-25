// <copyright file="ApiIndexRetentionHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Maintenance;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 定时裁剪接口索引：按保留天数与条数上限回收旧条目.
/// </summary>
/// <remarks>
/// <para>两条约束与内容块回收一致：</para>
/// <list type="number">
/// <item>爬虫运行时跳过本轮。索引正在被逐页追加，边写边重写整份索引容易把刚写入的行覆盖掉。</item>
/// <item>默认 dryRun，只统计不删除；确认过预计条数后再关掉。</item>
/// </list>
/// 索引是派生数据，删掉的条目仍能从 content 文件或 ExtractedData 重建（reindex）。
/// </remarks>
public sealed class ApiIndexRetentionHostedService : BackgroundService
{
    /// <summary>
    /// 配置节路径.
    /// </summary>
    public const string ConfigSectionPath = "crawlerConfig:Storage:ApiIndexRetention";

    /// <summary>
    /// 等待下一轮期间重读排程的粒度.
    /// </summary>
    /// <remarks>
    /// 改 <c>Enabled</c> / <c>IntervalHours</c> 后原来要等满旧周期才生效，观察到的是"改了没用"。
    /// 按 30 秒切片重读，最坏延迟 30 秒，代价是一次内存里的配置读。
    /// </remarks>
    private static readonly TimeSpan ConfigWatchSlice = TimeSpan.FromSeconds(30);

    private readonly IConfiguration configuration;
    private readonly IStorageProvider storageProvider;
    private readonly IServiceProvider serviceProvider;
    private readonly MaintenanceStatusRegistry statusRegistry;
    private readonly ILogger<ApiIndexRetentionHostedService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiIndexRetentionHostedService"/> class.
    /// </summary>
    /// <param name="configuration">应用配置.</param>
    /// <param name="storageProvider">存储提供程序.</param>
    /// <param name="serviceProvider">服务提供器，用于延迟解析爬虫引擎状态.</param>
    /// <param name="statusRegistry">维护任务状态登记表（<c>/status</c> 读的就是它）.</param>
    /// <param name="logger">日志.</param>
    public ApiIndexRetentionHostedService(
        IConfiguration configuration,
        IStorageProvider storageProvider,
        IServiceProvider serviceProvider,
        MaintenanceStatusRegistry statusRegistry,
        ILogger<ApiIndexRetentionHostedService> logger)
    {
        this.configuration = configuration;
        this.storageProvider = storageProvider;
        this.serviceProvider = serviceProvider;
        this.statusRegistry = statusRegistry;
        this.logger = logger;
    }

    /// <summary>
    /// 后台循环.
    /// </summary>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>任务.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (this.storageProvider is not IApiResponseIndex)
        {
            this.logger.LogInformation(
                "当前存储 {Storage} 不支持接口索引，跳过索引清理",
                this.storageProvider.GetType().Name);
            this.statusRegistry.Configure(
                MaintenanceStatusRegistry.ApiIndexRetention,
                enabled: false,
                unsupported: this.storageProvider.GetType().Name,
                note: "当前存储不支持接口索引，MaxEntries / RetentionDays 无处施加");
            return;
        }

        var options = this.ReadOptions();
        if (!options.Enabled)
        {
            // 这里用 Warning 而不是 Information：默认配置就是 false，而 MaxEntries / RetentionDays
            // 看起来像"已经在管了"。启动时不说清楚，等索引长到几十万条才发现没人清。
            this.logger.LogWarning(
                "接口索引自动清理未启用（{Section}:Enabled=false）：MaxEntries={Max} 与 RetentionDays={Days} 都不会生效，索引只会增长；如需启用请显式配置",
                ConfigSectionPath,
                options.MaxEntries,
                options.RetentionDays);
            this.statusRegistry.Configure(
                MaintenanceStatusRegistry.ApiIndexRetention,
                enabled: false,
                note: MaintenanceNotes.Describe(options));
            return;
        }

        this.statusRegistry.Configure(
            MaintenanceStatusRegistry.ApiIndexRetention,
            enabled: true,
            note: MaintenanceNotes.Describe(options));

        this.logger.LogInformation(
            "接口索引自动清理已启用：保留 {Days} 天、上限 {Max} 条、间隔 {Hours}h、首轮延迟 {Delay}min、dryRun={DryRun}",
            options.RetentionDays,
            options.MaxEntries,
            options.IntervalHours,
            options.InitialDelayMinutes,
            options.DryRun);

        try
        {
            await Task.Delay(TimeSpan.FromMinutes(Math.Max(0, options.InitialDelayMinutes)), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            options = this.ReadOptions();
            if (!options.Enabled)
            {
                this.logger.LogInformation("接口索引自动清理已关闭，后台循环退出");
                this.statusRegistry.Configure(
                    MaintenanceStatusRegistry.ApiIndexRetention,
                    enabled: false,
                    note: MaintenanceNotes.Describe(options));
                return;
            }

            var run = await this.RunOnceAsync(options, stoppingToken);

            // 失败（例如新库还没建表）不要等满一个周期，10 分钟后重试一次；nextRunAt 与 Delay 用同一个值
            var delay = run.RetrySoon
                ? TimeSpan.FromMinutes(10)
                : TimeSpan.FromHours(Math.Max(1, options.IntervalHours));
            this.RecordRun(run, DateTimeOffset.UtcNow.Add(delay));

            // 等下一轮，期间盯着排程有没有被改：改了就提前结束等待，回循环顶部重读并立即跑一轮，
            // 而不是继续睡满旧周期（用户改配置的意图就是"让新周期从现在起生效"）
            if (!await ConfigWatchDelay.WaitAsync(
                delay,
                this.ReadSchedule(),
                this.ReadSchedule,
                ConfigWatchSlice,
                stoppingToken,
                (old, current) => this.logger.LogInformation(
                    "接口索引清理排程已变更（enabled {OldEnabled}→{NewEnabled}，间隔 {OldHours}→{NewHours} 小时），不等满旧周期，立即重新排程",
                    old.Enabled,
                    current.Enabled,
                    old.Hours,
                    current.Hours)).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>
    /// 把一轮结果写进状态登记表（<c>/status</c> 的 <c>maintenance.apiIndexRetention</c>）.
    /// </summary>
    /// <param name="run">本轮结果.</param>
    /// <param name="nextRunAt">下一轮预计时间.</param>
    private void RecordRun((string Outcome, string? Detail, bool RetrySoon, IReadOnlyDictionary<string, long>? Counters) run, DateTimeOffset nextRunAt)
    {
        switch (run.Outcome)
        {
            case MaintenanceOutcomes.Skipped:
                this.statusRegistry.MarkSkipped(
                    MaintenanceStatusRegistry.ApiIndexRetention,
                    run.Detail ?? "crawlerBusy",
                    nextRunAt);
                break;
            case MaintenanceOutcomes.Failed:
                this.statusRegistry.MarkFailed(
                    MaintenanceStatusRegistry.ApiIndexRetention,
                    run.Detail ?? "unknown",
                    nextRunAt);
                break;
            case MaintenanceOutcomes.Unsupported:
                this.statusRegistry.Configure(
                    MaintenanceStatusRegistry.ApiIndexRetention,
                    enabled: false,
                    unsupported: run.Detail);
                break;
            default:
                this.statusRegistry.MarkCompleted(
                    MaintenanceStatusRegistry.ApiIndexRetention,
                    run.Counters,
                    nextRunAt);
                break;
        }
    }

    /// <summary>
    /// 执行一轮清理.
    /// </summary>
    /// <param name="options">当前配置.</param>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>本轮结果：结果码、说明、是否需要尽快重试、计数（写进 <c>/status</c>）.</returns>
    private async Task<(string Outcome, string? Detail, bool RetrySoon, IReadOnlyDictionary<string, long>? Counters)> RunOnceAsync(
        ApiIndexRetentionConfig options,
        CancellationToken stoppingToken)
    {
        if (this.IsCrawlerBusy())
        {
            this.logger.LogInformation("爬虫正在运行，本轮接口索引清理跳过");
            return (MaintenanceOutcomes.Skipped, "crawlerBusy", false, null);
        }

        try
        {
            // 后台服务可能比存储初始化更早跑起来（新库这时连表都还没有），
            // 这里先幂等初始化一次；SQLite / MySQL 都已改成可重复调用
            await this.storageProvider.InitializeAsync();

            var index = this.storageProvider as IApiResponseIndex;
            if (index == null)
            {
                return (MaintenanceOutcomes.Unsupported, this.storageProvider.GetType().Name, false, null);
            }

            var pruned = await index.PruneApiIndexAsync(
                new ApiIndexPruneOptions
                {
                    CutoffUtc = DateTime.UtcNow.AddDays(-Math.Max(1, options.RetentionDays)),
                    MaxEntries = options.MaxEntries,
                    DryRun = options.DryRun,
                },
                stoppingToken);

            this.logger.LogInformation(
                "接口索引清理完成：{Action} {Count} 条（dryRun={DryRun}）",
                options.DryRun ? "预计删除" : "删除",
                pruned,
                options.DryRun);

            return (
                MaintenanceOutcomes.Ok,
                null,
                false,
                new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    // dryRun 下这里就是"预计删除"的条数
                    ["pruned"] = pruned,
                });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 后台任务抛异常会带走整个宿主，清理失败只记日志，等下一轮
            this.logger.LogError(ex, "接口索引清理失败，将在下一轮重试");
            return (MaintenanceOutcomes.Failed, ex.Message, true, null);
        }
    }

    /// <summary>
    /// 爬虫是否正在运行.
    /// </summary>
    /// <returns>true 表示有任务在跑.</returns>
    private bool IsCrawlerBusy()
    {
        var engine = this.serviceProvider.GetService<CrawlerEngine>();
        return engine != null && engine.CurrentStatus == CrawlerStatus.Running;
    }

    /// <summary>
    /// 读取配置，缺省值即安全值.
    /// </summary>
    /// <returns>清理配置.</returns>
    private ApiIndexRetentionConfig ReadOptions()
    {
        // 与 prune / reindex 端点共用同一套默认值：文件后端把上限按 5 万收敛，SQL 后端仍是 10 万

        return ApiIndexRetentionConfigReader.Read(this.configuration, this.storageProvider, this.logger)
            ?? new ApiIndexRetentionConfig();
    }

    /// <summary>
    /// 读当前排程（只看开关与间隔；保留天数 / 条数上限在下一轮执行时自然生效，不必打断等待）.
    /// </summary>
    /// <returns>开关与间隔小时数.</returns>
    private (bool Enabled, int Hours) ReadSchedule()
    {
        var options = this.ReadOptions();
        return (options.Enabled, options.IntervalHours);
    }
}