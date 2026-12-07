// <copyright file="RawDataCleanupHostedService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore;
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

    private readonly IConfiguration configuration;
    private readonly IStorageProvider storageProvider;
    private readonly IServiceProvider serviceProvider;
    private readonly ILogger<RawDataCleanupHostedService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RawDataCleanupHostedService"/> class.
    /// </summary>
    /// <param name="configuration">应用配置.</param>
    /// <param name="storageProvider">存储提供程序.</param>
    /// <param name="serviceProvider">服务提供器，用于延迟解析爬虫引擎状态.</param>
    /// <param name="logger">日志.</param>
    public RawDataCleanupHostedService(
        IConfiguration configuration,
        IStorageProvider storageProvider,
        IServiceProvider serviceProvider,
        ILogger<RawDataCleanupHostedService> logger)
    {
        this.configuration = configuration;
        this.storageProvider = storageProvider;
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
        if (this.storageProvider is not IRawDataMaintenance)
        {
            this.logger.LogInformation(
                "当前存储 {Storage} 不支持清理 RawData，跳过定时清理",
                this.storageProvider.GetType().Name);
            return;
        }

        var options = this.ReadOptions();
        if (!options.Enabled)
        {
            this.logger.LogInformation(
                "历史 RawData 自动清理未开启（{Section}:Enabled=false），如需启用请显式配置",
                ConfigSectionPath);
            return;
        }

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
                this.logger.LogInformation("历史 RawData 自动清理已关闭，后台循环退出");
                return;
            }

            var succeeded = await this.RunOnceAsync(options, stoppingToken);

            try
            {
                var delay = succeeded
                    ? TimeSpan.FromHours(Math.Max(1, options.IntervalHours))
                    : TimeSpan.FromMinutes(10);
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 执行一轮清理.
    /// </summary>
    /// <param name="options">当前配置.</param>
    /// <param name="stoppingToken">停止令牌.</param>
    /// <returns>true 表示本轮正常完成（含跳过）；false 表示失败，调用方应尽快重试.</returns>
    private async Task<bool> RunOnceAsync(RawDataCleanupConfig options, CancellationToken stoppingToken)
    {
        if (this.IsCrawlerBusy())
        {
            this.logger.LogInformation("爬虫正在运行，本轮 RawData 清理跳过");
            return true;
        }

        try
        {
            // 后台服务可能早于存储初始化跑起来（新库这时连表都没有），先幂等初始化一次
            await this.storageProvider.InitializeAsync();

            if (this.storageProvider is not IRawDataMaintenance maintenance)
            {
                return true;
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
                "RawData 清理完成：{Action} {Cleared} 条（符合条件 {Eligible}，选中 {Selected}，约 {Bytes} 字节，失败 {Failures}）",
                options.DryRun ? "预计清理" : "清理",
                result.DryRun ? result.Selected : result.Cleared,
                result.Eligible,
                result.Selected,
                result.EstimatedBytesFreed,
                result.Failures);

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 后台任务抛异常会带走整个宿主，清理失败只记日志，等下一轮
            this.logger.LogError(ex, "历史 RawData 清理失败，将在下一轮重试");
            return false;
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
    private RawDataCleanupConfig ReadOptions()
    {
        return this.configuration.GetSection(ConfigSectionPath).Get<RawDataCleanupConfig>() ?? new RawDataCleanupConfig();
    }
}