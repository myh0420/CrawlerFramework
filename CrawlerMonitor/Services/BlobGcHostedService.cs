// <copyright file="BlobGcHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using System.IO;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerCore.Exceptions;
using CrawlerFramework.CrawlerCore.Maintenance;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Storage;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 定时回收内容块：按配置周期清理存储记录已不再引用的 blobs 文件.
/// </summary>
/// <remarks>
/// <para>两条硬约束：</para>
/// <list type="number">
/// <item>爬虫正在运行时跳过本轮。GC 与写入同时进行，可能在“记录已写、文件刚落地”的窗口里误删数据。</item>
/// <item>默认 dryRun + 不允许空引用集删除。删文件不可回滚，宁可先出统计让人确认。</item>
/// </list>
/// </remarks>
public sealed class BlobGcHostedService : BackgroundService
{
    /// <summary>
    /// 配置节路径.
    /// </summary>
    public const string ConfigSectionPath = "crawlerConfig:Storage:BlobGc";

    /// <summary>
    /// 存储配置节路径：blobs 目录由它决定（显式 blobDirectory 或跟随 fileSystemPath）.
    /// </summary>
    public const string StorageSectionPath = "crawlerConfig:Storage";

    /// <summary>
    /// 等待下一轮期间重读排程的粒度.
    /// </summary>
    /// <remarks>
    /// 改 <c>Enabled</c> / <c>IntervalHours</c> 后原来要等满旧周期才生效，观察到的是"改了没用"。
    /// 按 30 秒切片重读，最坏延迟 30 秒，代价是一次内存里的配置读。
    /// </remarks>
    private static readonly TimeSpan ConfigWatchSlice = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 运行期改 blobs 目录这条提示的重发间隔.
    /// </summary>
    /// <remarks>
    /// 目录在启动时就定下了，运行期改配置不会改变写入位置 —— 这条提示每轮都发会被埋掉，
    /// 只发一次又容易被滚动日志冲走，按 6 小时重发。
    /// </remarks>
    private static readonly TimeSpan BlobDirectoryDriftWarnInterval = TimeSpan.FromHours(6);

    private readonly IConfiguration configuration;
    private readonly BlobGarbageCollector collector;
    private readonly IServiceProvider serviceProvider;
    private readonly MaintenanceStatusRegistry statusRegistry;
    private readonly ILogger<BlobGcHostedService> logger;
    private readonly ContentBlobStore blobStore;

    /// <summary>
    /// 上次就"运行期改了 blobs 目录"发出提示的时间；用于节流，不参与任何目录决策.
    /// </summary>
    private DateTimeOffset? blobDirectoryDriftWarnedAt;

    /// <summary>
    /// 放行窗口闸：同一进程内同一个 allowUntil 只用一次.
    /// </summary>
    private readonly BlobGcAllowanceGate allowanceGate = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="BlobGcHostedService"/> class.
    /// </summary>
    /// <param name="configuration">应用配置.</param>
    /// <param name="collector">回收器.</param>
    /// <param name="blobStore">内容块仓库，用于输出实际目录.</param>
    /// <param name="serviceProvider">服务提供器，用于延迟解析爬虫引擎状态.</param>
    /// <param name="statusRegistry">维护任务状态登记表（<c>/status</c> 读的就是它）.</param>
    /// <param name="logger">日志.</param>
    public BlobGcHostedService(
        IConfiguration configuration,
        BlobGarbageCollector collector,
        ContentBlobStore blobStore,
        IServiceProvider serviceProvider,
        MaintenanceStatusRegistry statusRegistry,
        ILogger<BlobGcHostedService> logger)
    {
        this.configuration = configuration;
        this.collector = collector;
        this.blobStore = blobStore;
        this.serviceProvider = serviceProvider;
        this.statusRegistry = statusRegistry;
        this.logger = logger;
    }

    /// <summary>
    /// blobs 目录与旧默认根分居时提示一次迁移.
    /// </summary>
    /// <remarks>
    /// 分居本身不是运行期故障：写入与回收用的是同一个 <see cref="ContentBlobStore"/> 实例，
    /// 块也照常读写。但它破坏「数据目录自包含」—— 只备份数据目录会漏掉全部原始字节，
    /// 记录里的 <c>ContentFile</c> 在还原后变成悬空引用。这时候最该做的是让人知道，而不是静默。
    /// 只提示、不搬文件：块可能有几十 GB，自动移动失败会留下半套数据，比不搬更糟。
    /// </remarks>
    private void WarnIfSplitFromDefaultRoot()
    {
        string legacy;
        string current;
        try
        {
            legacy = Path.GetFullPath(ContentBlobStore.DefaultRootDirectory);
            current = Path.GetFullPath(this.blobStore.RootDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (string.Equals(current, legacy, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(legacy))
        {
            return;
        }

        int count;
        try
        {
            count = Directory.EnumerateFiles(legacy, "*", SearchOption.AllDirectories).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (count == 0)
        {
            // 默认根是空的：这只是一次从没在旧路径上跑过的部署，没有历史块要迁
            return;
        }

        this.logger.LogWarning(
            "内容块目录与数据目录分居：当前写 {Current}，但旧默认根 {Legacy} 里还有 {Count} 个历史块。"
            + "这些块由旧路径写入，新路径下读不到 —— 备份数据目录会漏掉它们，记录的 ContentFile 在还原后会变成悬空引用。"
            + "若要保留历史内容，把 {Legacy} 下的文件迁移到 {Current}；若要继续用旧目录，显式配置 crawlerConfig:Storage:blobDirectory 指回去",
            current,
            legacy,
            count,
            legacy,
            current);
    }

    /// <summary>
    /// 后台循环.
    /// </summary>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>任务.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        this.WarnIfSplitFromDefaultRoot();
        this.WarnIfBlobDirectoryChangedAtRuntime();

        var options = this.ReadOptions();
        if (!options.Enabled)
        {
            // 关闭态：dryRun / allowEmptyReferenceSet / allowUntil 全都是摆设，
            // 一句话说清"这次配置不会发生什么"，同时进日志与 /status 的 note
            var disabledNote = MaintenanceNotes.Describe(options, DateTimeOffset.UtcNow);
            this.logger.LogWarning(
                "内容块自动回收未启用：{Note}；如需启用请显式配置（{Section}:Enabled=true）；当前 blobs 目录：{Dir}",
                disabledNote,
                ConfigSectionPath,
                this.blobStore.RootDirectory);
            this.statusRegistry.Configure(
                MaintenanceStatusRegistry.BlobGc,
                enabled: false,
                note: disabledNote);
            return;
        }

        this.statusRegistry.Configure(
            MaintenanceStatusRegistry.BlobGc,
            enabled: true,
            note: MaintenanceNotes.Describe(options, DateTimeOffset.UtcNow));
        this.logger.LogInformation(
            "内容块自动回收已启用：间隔 {Hours}h，首轮延迟 {Delay}min，dryRun={DryRun}，blobs 目录：{Dir}",
            options.IntervalHours,
            options.InitialDelayMinutes,
            options.DryRun,
            this.blobStore.RootDirectory);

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
            this.WarnIfBlobDirectoryChangedAtRuntime();

            options = this.ReadOptions();
            if (!options.Enabled)
            {
                var closedNote = MaintenanceNotes.Describe(options, DateTimeOffset.UtcNow);
                this.logger.LogWarning("内容块自动回收已关闭，后台循环退出：{Note}", closedNote);
                this.statusRegistry.Configure(
                    MaintenanceStatusRegistry.BlobGc,
                    enabled: false,
                    note: closedNote);
                return;
            }

            var run = await this.RunOnceAsync(options, stoppingToken);

            // 回收没有"失败后 10 分钟重试"的分支：所有异常都在 RunOnceAsync 里落到结果码上，
            // 下一轮统一按配置间隔，所以 nextRunAt 只有一个算式
            var interval = TimeSpan.FromHours(Math.Max(1, options.IntervalHours));
            var nextRunAt = DateTimeOffset.UtcNow.Add(interval);
            this.RecordRun(run, nextRunAt);

            // 等下一轮，期间盯着排程有没有被改：改了就提前结束等待，回循环顶部重读并立即跑一轮，
            // 而不是继续睡满旧周期（用户改配置的意图就是"让新周期从现在起生效"）
            if (!await ConfigWatchDelay.WaitAsync(
                interval,
                this.ReadSchedule(),
                this.ReadSchedule,
                ConfigWatchSlice,
                stoppingToken,
                (old, current) => this.logger.LogInformation(
                    "内容块回收排程已变更（enabled {OldEnabled}→{NewEnabled}，间隔 {OldHours}→{NewHours} 小时），不等满旧周期，立即重新排程",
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
    /// 把一轮结果写进状态登记表（<c>/status</c> 的 <c>maintenance.blobGc</c>）.
    /// </summary>
    /// <param name="run">本轮结果.</param>
    /// <param name="nextRunAt">下一轮预计时间.</param>
    private void RecordRun((string Outcome, string? Detail, IReadOnlyDictionary<string, long>? Counters) run, DateTimeOffset nextRunAt)
    {
        switch (run.Outcome)
        {
            case MaintenanceOutcomes.Skipped:
                this.statusRegistry.MarkSkipped(
                    MaintenanceStatusRegistry.BlobGc,
                    run.Detail ?? "crawlerBusy",
                    nextRunAt);
                break;
            case MaintenanceOutcomes.Failed:
                this.statusRegistry.MarkFailed(
                    MaintenanceStatusRegistry.BlobGc,
                    run.Detail ?? "unknown",
                    nextRunAt);
                break;
            case MaintenanceOutcomes.Blocked:
                this.statusRegistry.MarkBlocked(
                    MaintenanceStatusRegistry.BlobGc,
                    run.Detail ?? "referenceSetUntrusted",
                    nextRunAt);
                break;
            default:
                this.statusRegistry.MarkCompleted(
                    MaintenanceStatusRegistry.BlobGc,
                    run.Counters,
                    nextRunAt);
                break;
        }
    }

    /// <summary>
    /// 执行一轮回收.
    /// </summary>
    /// <param name="options">当前配置.</param>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>本轮结果：结果码、说明、计数（写进 <c>/status</c>）.</returns>
    private async Task<(string Outcome, string? Detail, IReadOnlyDictionary<string, long>? Counters)> RunOnceAsync(
        BlobGcConfig options,
        CancellationToken stoppingToken)
    {
        if (this.IsCrawlerBusy())
        {
            // 正在爬取时删文件等于和写入抢同一个目录，直接跳过，下一轮再说
            this.logger.LogInformation("爬虫正在运行，本轮内容块回收跳过");
            return (MaintenanceOutcomes.Skipped, "crawlerBusy", null);
        }

        try
        {
            var allowance = this.allowanceGate.Evaluate(options, DateTimeOffset.UtcNow);
            this.LogAllowance(allowance, options);

            var result = await this.collector.CollectAsync(
                dryRun: options.DryRun,
                allowEmptyReferenceSet: allowance.Permitted,
                cancellationToken: stoppingToken);

            // 只有“这次放行真的被用上了”才消耗掉它：引用集非空说明没靠它放行，
            // 别把一次白跑当成已用掉，否则真需要放行的下一轮会被 already-used 拦下
            if (allowance.Permitted
                && !options.DryRun
                && result.TotalBlobs > 0
                && result.ReferencedBlobs == 0)
            {
                this.allowanceGate.MarkConsumed(allowance);
            }

            this.logger.LogInformation(
                "内容块回收完成：总数 {Total}，被引用 {Referenced}，孤儿 {Orphan}，删除 {Deleted}，释放 {Bytes} 字节，失败 {Errors}（dryRun={DryRun}，引用集扫描 {Scanned}/读失败 {Unreadable}）",
                result.TotalBlobs,
                result.ReferencedBlobs,
                result.OrphanBlobs,
                result.DeletedBlobs,
                result.DeletedBytes,
                result.Errors.Count,
                options.DryRun,
                ReferenceScanReporting.DescribeForLog(result.RecordsScanned),
                result.RecordsUnreadable);

            if (options.DryRun && result.OrphanBlobs > 0)
            {
                this.logger.LogInformation(
                    "当前为 dryRun，未删除任何文件；确认 {Orphan} 个孤儿块可删后，把 {Section}:DryRun 设为 false 即生效",
                    result.OrphanBlobs,
                    ConfigSectionPath);
            }

            return (MaintenanceOutcomes.Ok, null, Counters(result));
        }
        catch (UntrustedReferenceSetException ex)
        {
            // 引用集不可信属于“保护性拒绝”，不是故障；两种原因的修法不同，分开说
            if (ex.Reason == UntrustedReferenceSetReason.PartialRead)
            {
                this.logger.LogWarning(
                    "内容块回收被拦截：{Message} 明细：{Errors} 如需带着残缺引用集继续，把 {Section}:AllowUntil 设成未来的 ISO 时间戳（并保留 AllowEmptyReferenceSet=true）",
                    ex.Message,
                    string.Join(" | ", ex.Errors),
                    ConfigSectionPath);
            }
            else
            {
                this.logger.LogWarning(
                    "内容块回收被拦截：{Message} 如需临时放行，把 {Section}:AllowUntil 设成未来的 ISO 时间戳（并保留 AllowEmptyReferenceSet=true）",
                    ex.Message,
                    ConfigSectionPath);
            }

            return (MaintenanceOutcomes.Blocked, ex.Message, null);
        }
        catch (InvalidOperationException ex)
        {
            // 同上：配置/环境不成立导致的拒绝，重试也一样，标记成 blocked 而不是 failed
            this.logger.LogWarning("内容块回收被拦截：{Message}", ex.Message);
            return (MaintenanceOutcomes.Blocked, ex.Message, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 后台任务抛异常会带走整个宿主，回收失败只记日志，等下一轮
            this.logger.LogError(ex, "内容块回收失败，将在下一轮重试");
            return (MaintenanceOutcomes.Failed, ex.Message, null);
        }
    }

    /// <summary>
    /// 把回收结果摊成 <c>/status</c> 里的计数字典.
    /// </summary>
    /// <param name="result">回收结果.</param>
    /// <returns>计数（字段名与日志一致）.</returns>
    private static IReadOnlyDictionary<string, long> Counters(BlobGarbageCollectionResult result)
    {
        return new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["total"] = result.TotalBlobs,
            ["referenced"] = result.ReferencedBlobs,
            ["orphans"] = result.OrphanBlobs,

            // dryRun 下 deleted 恒为 0，孤儿数看 orphans
            ["deleted"] = result.DeletedBlobs,
            ["bytes"] = result.DeletedBytes,
            ["errors"] = result.Errors.Count,
            ["recordsScanned"] = result.RecordsScanned,
            ["recordsUnreadable"] = result.RecordsUnreadable,
        };
    }

    /// <summary>
    /// 把放行窗口的判定结果写进日志：没配就一句不说，配了但条件不成立必须留痕.
    /// </summary>
    /// <param name="allowance">判定结果.</param>
    /// <param name="options">当前配置.</param>
    private void LogAllowance(BlobGcAllowanceState allowance, BlobGcConfig options)
    {
        if (!allowance.HasIntent)
        {
            return;
        }

        switch (allowance.Reason)
        {
            case BlobGcAllowanceGate.ReasonWindowActive:
                this.logger.LogWarning(
                    "空引用集放行处于窗口内：截止 {Until:o}，dryRun={DryRun}；该窗口在本进程内只用一次",
                    allowance.Until,
                    options.DryRun);
                break;
            case BlobGcAllowanceGate.ReasonWindowExpired:
                this.logger.LogWarning(
                    "空引用集放行已过期：截止 {Until:o} 早于当前时间，本轮不放行（过期不顺延，请显式改写 {Section}:AllowUntil）",
                    allowance.Until,
                    ConfigSectionPath);
                break;
            case BlobGcAllowanceGate.ReasonAlreadyUsed:
                this.logger.LogWarning(
                    "空引用集放行已在本次进程内用过（截止 {Until:o}），本轮不放行",
                    allowance.Until);
                break;
            case BlobGcAllowanceGate.ReasonUntilMissing:
                this.logger.LogWarning(
                    "{Section}:AllowEmptyReferenceSet=true 但缺少 AllowUntil，不放行：永久开着的“空引用也删”是自毁开关",
                    ConfigSectionPath);
                break;
            case BlobGcAllowanceGate.ReasonUntilInvalid:
                this.logger.LogWarning(
                    "{Section}:AllowUntil 不是合法的 ISO 8601 时间戳，按不放行处理",
                    ConfigSectionPath);
                break;
            case BlobGcAllowanceGate.ReasonSwitchOff:
                this.logger.LogWarning(
                    "{Section}:AllowUntil 已配置但 AllowEmptyReferenceSet 不为 true，不放行（时间戳被忽略）",
                    ConfigSectionPath);
                break;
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
    /// <returns>回收配置.</returns>
    private BlobGcConfig ReadOptions()
    {
        return this.configuration.GetTolerant<BlobGcConfig>(ConfigSectionPath, this.logger) ?? new BlobGcConfig();
    }

    /// <summary>
    /// 读当前排程（只看开关与间隔；dryRun / 空引用集等参数在下一轮执行时自然生效，不必打断等待）.
    /// </summary>
    /// <returns>开关与间隔小时数.</returns>
    private (bool Enabled, int Hours) ReadSchedule()
    {
        var options = this.ReadOptions();
        return (options.Enabled, options.IntervalHours);
    }

    /// <summary>
    /// 配置里的 blobs 目录与进程实际在用的目录不一致时提示：目录在启动时解析一次，改动要重启才生效.
    /// </summary>
    /// <remarks>
    /// 只说事实，不改行为：重启前写入仍在旧目录，回收也只扫旧目录。
    /// 这比"周期性复检分居"更有用 —— 分居的两端在进程生命周期内都不会变，复检永远得出同一个结论。
    /// </remarks>
    private void WarnIfBlobDirectoryChangedAtRuntime()
    {
        var storage = this.configuration.GetSection(StorageSectionPath);
        var expected = BlobDirectoryResolver.Resolve(
            storage["blobDirectory"],
            storage["fileSystemPath"],
            storage["type"]);
        if (expected is null)
        {
            return;
        }

        string configuredPath;
        string actualPath;
        try
        {
            configuredPath = Path.GetFullPath(expected);
            actualPath = Path.GetFullPath(this.blobStore.RootDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (string.Equals(configuredPath, actualPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (this.blobDirectoryDriftWarnedAt is { } last
            && DateTimeOffset.UtcNow - last < BlobDirectoryDriftWarnInterval)
        {
            return;
        }

        this.blobDirectoryDriftWarnedAt = DateTimeOffset.UtcNow;
        this.logger.LogWarning(
            "运行期改动的 blobs 目录不会生效：配置现在是 {Configured}，进程仍在用启动时解析出的 {Actual}。"
            + "写入与回收都跟着 {Actual} 走，要切到新目录请重启进程（历史块不会自动搬过去）",
            configuredPath,
            actualPath,
            actualPath);
    }
}