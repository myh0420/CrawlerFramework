// <copyright file="ApiIndexRetentionHostedService.cs" company="PlaceholderCompany">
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

    private readonly IConfiguration configuration;
    private readonly IStorageProvider storageProvider;
    private readonly IServiceProvider serviceProvider;
    private readonly ILogger<ApiIndexRetentionHostedService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiIndexRetentionHostedService"/> class.
    /// </summary>
    /// <param name="configuration">应用配置.</param>
    /// <param name="storageProvider">存储提供程序.</param>
    /// <param name="serviceProvider">服务提供器，用于延迟解析爬虫引擎状态.</param>
    /// <param name="logger">日志.</param>
    public ApiIndexRetentionHostedService(
        IConfiguration configuration,
        IStorageProvider storageProvider,
        IServiceProvider serviceProvider,
        ILogger<ApiIndexRetentionHostedService> logger)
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
        if (this.storageProvider is not IApiResponseIndex)
        {
            this.logger.LogInformation(
                "当前存储 {Storage} 不支持接口索引，跳过索引清理",
                this.storageProvider.GetType().Name);
            return;
        }

        var options = this.ReadOptions();
        if (!options.Enabled)
        {
            this.logger.LogInformation(
                "接口索引自动清理未开启（{Section}:Enabled=false），如需启用请显式配置",
                ConfigSectionPath);
            return;
        }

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
                return;
            }

            var succeeded = await this.RunOnceAsync(options, stoppingToken);

            try
            {
                // 失败（例如新库还没建表）不要等满一个周期，10 分钟后重试一次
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
    private async Task<bool> RunOnceAsync(ApiIndexRetentionConfig options, CancellationToken stoppingToken)
    {
        if (this.IsCrawlerBusy())
        {
            this.logger.LogInformation("爬虫正在运行，本轮接口索引清理跳过");
            return true;
        }

        try
        {
            // 后台服务可能比存储初始化更早跑起来（新库这时连表都还没有），
            // 这里先幂等初始化一次；SQLite / MySQL 都已改成可重复调用
            await this.storageProvider.InitializeAsync();

            var index = this.storageProvider as IApiResponseIndex;
            if (index == null)
            {
                return true;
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

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 后台任务抛异常会带走整个宿主，清理失败只记日志，等下一轮
            this.logger.LogError(ex, "接口索引清理失败，将在下一轮重试");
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
    private ApiIndexRetentionConfig ReadOptions()
    {
        // 与 prune / reindex 端点共用同一套默认值：文件后端把上限按 5 万收敛，SQL 后端仍是 10 万

        return ApiIndexRetentionConfigReader.Read(this.configuration, this.storageProvider) ?? new ApiIndexRetentionConfig();
    }
}