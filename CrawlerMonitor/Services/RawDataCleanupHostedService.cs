// <copyright file="RawDataCleanupHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerCore.Maintenance;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 定时清理历史原始字节（RawData）：按保留天数把旧记录的原始字节置空.
/// </summary>
/// <remarks>
/// <para>三条约束：</para>
/// <list type="number">
/// <item>爬虫运行时跳过本轮。文件后端要重写整份 JSON，和正在写入的结果会互相覆盖。</item>
/// <item>默认 dryRun，只统计不删除；先看一轮预计释放多少字节，再决定关不关。</item>
/// <item>单轮有 <c>MaxRecords</c> 上限，剩下的留给下一轮，避免一次改掉几十万行。</item>
/// </list>
/// 只清 <c>RawData</c>，解码后的正文与内容块引用一律不动。
/// </remarks>
public sealed class RawDataCleanupHostedService : BackgroundService
{
    /// <summary>
    /// 配置节路径.
    /// </summary>
    public const string ConfigSectionPath = "crawlerConfig:Storage:RawDataCleanup";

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
    private readonly ILogger<RawDataCleanupHostedService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RawDataCleanupHostedService"/> class.
    /// </summary>
    /// <param name="configuration">应用配置.</param>
    /// <param name="storageProvider">存储提供程序.</param>
    /// <param name="serviceProvider">服务提供器，用于延迟解析爬虫引擎状态.</param>
    /// <param name="statusRegistry">维护任务状态登记表（<c>/status</c> 读的就是它）.</param>
    /// <param name="logger">日志.</param>
    public RawDataCleanupHostedService(
        IConfiguration configuration,
        IStorageProvider storageProvider,
        IServiceProvider serviceProvider,
        MaintenanceStatusRegistry statusRegistry,
        ILogger<RawDataCleanupHostedService> logger)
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
        if (this.storageProvider is not IRawDataMaintenance)
        {
            this.logger.LogInformation(
                "当前存储 {Storage} 不支持清理 RawData，跳过定时清理",
                this.storageProvider.GetType().Name);
            this.statusRegistry.Configure(
                MaintenanceStatusRegistry.RawDataCleanup,
                enabled: false,
                unsupported: this.storageProvider.GetType().Name);
            return;
        }

        var options = this.ReadOptions();
        if (!options.Enabled)
        {
            // 配置里 RetentionDays/MaxRecords 有值，但开关关着时这两个数一个都不参与计算：
            // 把这句话同时写进日志和 /status 的 note，避免"看着在清、其实没清"
            var disabledNote = MaintenanceNotes.Describe(options);
            this.logger.LogWarning(
                "历史 RawData 自动清理未启用：{Note}；如需启用请显式配置（{Section}:Enabled=true）",
                disabledNote,
                ConfigSectionPath);
            this.statusRegistry.Configure(
                MaintenanceStatusRegistry.RawDataCleanup,
                enabled: false,
                note: disabledNote);
            return;
        }

        this.statusRegistry.Configure(
            MaintenanceStatusRegistry.RawDataCleanup,
            enabled: true,
            note: MaintenanceNotes.Describe(options));

        this.logger.LogInformation(
            "历史 RawData 自动清理已启用：保留 {Days} 天、单轮上限 {Max} 条、间隔 {Hours}h、首轮延迟 {Delay}min、dryRun={DryRun}",
            options.RetentionDays,
            options.MaxRecords,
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
                var closedNote = MaintenanceNotes.Describe(options);
                this.logger.LogWarning("历史 RawData 自动清理已关闭，后台循环退出：{Note}", closedNote);
                this.statusRegistry.Configure(
                    MaintenanceStatusRegistry.RawDataCleanup,
                    enabled: false,
                    note: closedNote);
                return;
            }

            var run = await this.RunOnceAsync(options, stoppingToken);

            // 失败按 10 分钟重试，其余按配置间隔；nextRunAt 与真正 Delay 用的是同一个 delay，
            // 否则 /status 报的"下次运行"会和实际排程差一个数量级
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
                    "历史 RawData 清理排程已变更（enabled {OldEnabled}→{NewEnabled}，间隔 {OldHours}→{NewHours} 小时），不等满旧周期，立即重新排程",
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
    /// 把一轮结果写进状态登记表（<c>/status</c> 的 <c>maintenance.rawDataCleanup</c>）.
    /// </summary>
    /// <param name="run">本轮结果.</param>
    /// <param name="nextRunAt">下一轮预计时间.</param>
    private void RecordRun((string Outcome, string? Detail, bool RetrySoon, IReadOnlyDictionary<string, long>? Counters) run, DateTimeOffset nextRunAt)
    {
        switch (run.Outcome)
        {
            case MaintenanceOutcomes.Skipped:
                this.statusRegistry.MarkSkipped(
                    MaintenanceStatusRegistry.RawDataCleanup,
                    run.Detail ?? "crawlerBusy",
                    nextRunAt);
                break;
            case MaintenanceOutcomes.Failed:
                this.statusRegistry.MarkFailed(
                    MaintenanceStatusRegistry.RawDataCleanup,
                    run.Detail ?? "unknown",
                    nextRunAt);
                break;
            case MaintenanceOutcomes.Unsupported:
                this.statusRegistry.Configure(
                    MaintenanceStatusRegistry.RawDataCleanup,
                    enabled: false,
                    unsupported: run.Detail);
                break;
            default:
                this.statusRegistry.MarkCompleted(
                    MaintenanceStatusRegistry.RawDataCleanup,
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
        RawDataCleanupConfig options,
        CancellationToken stoppingToken)
    {
        if (this.IsCrawlerBusy())
        {
            this.logger.LogInformation("爬虫正在运行，本轮 RawData 清理跳过");
            return (MaintenanceOutcomes.Skipped, "crawlerBusy", false, null);
        }

        try
        {
            // 后台服务可能早于存储初始化跑起来（新库这时连表都没有），先幂等初始化一次
            await this.storageProvider.InitializeAsync();

            if (this.storageProvider is not IRawDataMaintenance maintenance)
            {
                return (MaintenanceOutcomes.Unsupported, this.storageProvider.GetType().Name, false, null);
            }

            var result = await maintenance.ClearRawDataAsync(
                new RawDataCleanupOptions
                {
                    CutoffUtc = DateTime.UtcNow.AddDays(-Math.Max(1, options.RetentionDays)),
                    MaxRecords = options.MaxRecords,
                    DryRun = options.DryRun,
                },
                stoppingToken);

            this.logger.LogInformation(
                "RawData 清理完成：{Action} {Cleared} 条（符合条件 {Eligible}，选中 {Selected}，约 {Bytes} 字节，失败 {Failures}，剩余 {Remaining}）",
                options.DryRun ? "预计清理" : "清理",
                result.DryRun ? result.Selected : result.Cleared,
                result.Eligible,
                result.Selected,
                result.EstimatedBytesFreed,
                result.Failures,
                result.Remaining);

            // 被上限截断时必须喊出来：只报"清理 5000 条"而不报"还欠 95000 条"，
            // 读日志的人会以为保留策略已经生效，实际要 19 天才能追上
            if (result.Remaining > 0)
            {
                var maxRecords = options.MaxRecords;
                var hours = Math.Max(1, options.IntervalHours);
                if (maxRecords > 0)
                {
                    // 有上限：remaining 一定是被截断剩下的
                    var rounds = EstimateRounds(result.Remaining, maxRecords);
                    this.logger.LogWarning(
                        "RawData 清理落后 {Remaining} 条：本轮被单轮上限 {Max} 条截断。按当前间隔 {Hours}h 约需再跑 {Rounds} 轮"
                        + "（约 {Days:0.#} 天）才能追上；不想等就把 {Section}:MaxRecords 调大（<=0 表示不限）或缩短 IntervalHours",
                        result.Remaining,
                        maxRecords,
                        hours,
                        rounds,
                        rounds * hours / 24.0,
                        ConfigSectionPath);
                }
                else
                {
                    // 没设上限还剩下，只可能是单条失败：说清是失败，别把人往"调大上限"上引
                    this.logger.LogWarning(
                        "RawData 清理未能清空：未设单轮上限但仍剩 {Remaining} 条，其中失败 {Failures} 条（坏文件、锁冲突等），详见上方的逐条告警",
                        result.Remaining,
                        result.Failures);
                }
            }

            return (MaintenanceOutcomes.Ok, null, false, Counters(result));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 后台任务抛异常会带走整个宿主，清理失败只记日志，等下一轮
            this.logger.LogError(ex, "历史 RawData 清理失败，将在下一轮重试");
            return (MaintenanceOutcomes.Failed, ex.Message, true, null);
        }
    }

    /// <summary>
    /// 把清理结果摊成 <c>/status</c> 里的计数字典.
    /// </summary>
    /// <param name="result">清理结果.</param>
    /// <returns>计数（字段名与日志一致，便于对照）.</returns>
    /// <remarks>
    /// dry-run 下 <c>cleared</c> 恒为 0，要看"预计清掉多少"读 <c>selected</c>；
    /// 这一点不靠这个字典解释，靠 <c>dryRun</c> 配置本身在 README 里说清楚。
    /// </remarks>
    private static IReadOnlyDictionary<string, long> Counters(RawDataCleanupResult result)
    {
        return new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["scanned"] = result.Scanned,
            ["eligible"] = result.Eligible,
            ["selected"] = result.Selected,
            ["cleared"] = result.Cleared,
            ["failures"] = result.Failures,
            ["remaining"] = result.Remaining,
            ["estimatedBytesFreed"] = result.EstimatedBytesFreed,
            ["elapsedMs"] = result.ElapsedMilliseconds,
        };
    }

    /// <summary>
    /// 估计按当前单轮上限还要跑几轮才能把剩余的清完.
    /// </summary>
    /// <param name="remaining">仍待清理的条数.</param>
    /// <param name="maxRecords">单轮上限；小于等于 0 表示不限.</param>
    /// <returns>轮数；未设上限时返回 0，表示"下一轮就该清完".</returns>
    /// <remarks>
    /// 这是给人读的估算，不是精确排程：它假设下一轮的符合条件条数不增加。
    /// 抓取仍在继续时新增记录会让实际轮数变多，但用来判断"是不是差一个数量级"已经够。
    /// </remarks>
    private static int EstimateRounds(long remaining, int maxRecords)
    {
        if (remaining <= 0)
        {
            return 0;
        }

        if (maxRecords <= 0)
        {
            return 0;
        }

        return (int)Math.Ceiling((double)remaining / maxRecords);
    }

    /// <summary>
    /// 爬虫是否正在运行.
    /// </summary>
    /// <returns>true 表示有任务在跑.</returns>
    private bool IsCrawlerBusy()    {
        var engine = this.serviceProvider.GetService<CrawlerEngine>();
        return engine != null && engine.CurrentStatus == CrawlerStatus.Running;
    }

    /// <summary>
    /// 读取配置，缺省值即安全值.
    /// </summary>
    /// <returns>清理配置.</returns>
    private RawDataCleanupConfig ReadOptions()
    {
        return this.configuration.GetTolerant<RawDataCleanupConfig>(ConfigSectionPath, this.logger)
            ?? new RawDataCleanupConfig();
    }

    /// <summary>
    /// 读当前排程（只看开关与间隔；保留天数 / 单轮上限在下一轮执行时自然生效，不必打断等待）.
    /// </summary>
    /// <returns>开关与间隔小时数.</returns>
    private (bool Enabled, int Hours) ReadSchedule()
    {
        var options = this.ReadOptions();
        return (options.Enabled, options.IntervalHours);
    }
}