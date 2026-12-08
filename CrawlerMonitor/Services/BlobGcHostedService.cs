// <copyright file="BlobGcHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Exceptions;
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

    private readonly IConfiguration configuration;
    private readonly BlobGarbageCollector collector;
    private readonly IServiceProvider serviceProvider;
    private readonly ILogger<BlobGcHostedService> logger;
    private readonly ContentBlobStore blobStore;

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
    /// <param name="logger">日志.</param>
    public BlobGcHostedService(
        IConfiguration configuration,
        BlobGarbageCollector collector,
        ContentBlobStore blobStore,
        IServiceProvider serviceProvider,
        ILogger<BlobGcHostedService> logger)
    {
        this.configuration = configuration;
        this.collector = collector;
        this.blobStore = blobStore;
        this.serviceProvider = serviceProvider;
        this.logger = logger;
    }

    /// <summary>
    /// 后台循环.
    /// </summary>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>任务.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = this.ReadOptions();
        if (!options.Enabled)
        {
            this.logger.LogInformation(
                "内容块自动回收未开启（{Section}:Enabled=false），如需启用请显式配置；当前 blobs 目录：{Dir}",
                ConfigSectionPath,
                this.blobStore.RootDirectory);
            return;
        }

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
            options = this.ReadOptions();
            if (!options.Enabled)
            {
                this.logger.LogInformation("内容块自动回收已关闭，后台循环退出");
                return;
            }

            await this.RunOnceAsync(options, stoppingToken);

            try
            {
                await Task.Delay(TimeSpan.FromHours(Math.Max(1, options.IntervalHours)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 执行一轮回收.
    /// </summary>
    /// <param name="options">当前配置.</param>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>任务.</returns>
    private async Task RunOnceAsync(BlobGcConfig options, CancellationToken stoppingToken)
    {
        if (this.IsCrawlerBusy())
        {
            // 正在爬取时删文件等于和写入抢同一个目录，直接跳过，下一轮再说
            this.logger.LogInformation("爬虫正在运行，本轮内容块回收跳过");
            return;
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
                "内容块回收完成：总数 {Total}，被引用 {Referenced}，孤儿 {Orphan}，删除 {Deleted}，释放 {Bytes} 字节，失败 {Errors}（dryRun={DryRun}，引用集 {Scanned} 条/读失败 {Unreadable}）",
                result.TotalBlobs,
                result.ReferencedBlobs,
                result.OrphanBlobs,
                result.DeletedBlobs,
                result.DeletedBytes,
                result.Errors.Count,
                options.DryRun,
                result.RecordsScanned,
                result.RecordsUnreadable);

            if (options.DryRun && result.OrphanBlobs > 0)
            {
                this.logger.LogInformation(
                    "当前为 dryRun，未删除任何文件；确认 {Orphan} 个孤儿块可删后，把 {Section}:DryRun 设为 false 即生效",
                    result.OrphanBlobs,
                    ConfigSectionPath);
            }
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
        }
        catch (InvalidOperationException ex)
        {
            this.logger.LogWarning("内容块回收被拦截：{Message}", ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 后台任务抛异常会带走整个宿主，回收失败只记日志，等下一轮
            this.logger.LogError(ex, "内容块回收失败，将在下一轮重试");
        }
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
        return this.configuration.GetSection(ConfigSectionPath).Get<BlobGcConfig>() ?? new BlobGcConfig();
    }
}