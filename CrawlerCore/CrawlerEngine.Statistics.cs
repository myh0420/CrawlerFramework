// <copyright file="CrawlerEngine.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore;

using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using CrawlerCore.AntiBot;
using CrawlerCore.ErrorHandling;
using CrawlerCore.Metrics;
using CrawlerCore.Plugins;
using CrawlerCore.Retry;
using CrawlerCore.Robots;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Events;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using CrawlerFramework.CrawlerCore.Exceptions;
using System.Collections.Concurrent;

public partial class CrawlerEngine
{
    /// <summary>
    /// 自适应队列阈值管理器，根据历史队列长度数据动态调整高/低队列阈值，实现更智能的线程池调整策略.
    /// </summary>
    /// <remarks>
    /// 该方法通过分析历史队列长度数据，计算平均值和标准差，动态调整队列阈值，使线程池能够更智能地响应不同的负载情况：
    /// <list type="bullet">
    /// <item>收集足够的历史数据点（至少10个）来确保统计分析的可靠性</item>
    /// <item>计算队列长度的平均值、最大值、最小值和标准差</item>
    /// <item>基于平均值和标准差动态调整高/低队列阈值，使阈值能够适应负载的波动</item>
    /// <item>确保阈值在合理范围内（高阈值不超过最大工作线程数的10倍，低阈值不小于1）</item>
    /// <item>限制阈值变化幅度，避免频繁大幅波动（变化幅度不超过当前平均值的30%）</item>
    /// </list>
    /// </remarks>
    private void AdaptiveThresholdManager()
    {
        if (this.queueLengthHistory.Count < 10) // 需要足够的历史数据
            return;

        var history = this.queueLengthHistory.ToArray();
        int currentAvg = (int)history.Average();
        int currentMax = history.Max();
        int currentMin = history.Min();

        // 计算标准差，衡量队列长度的波动
        double variance = history.Select(x => Math.Pow(x - currentAvg, 2)).Average();
        double stdDev = Math.Sqrt(variance);

        // 根据历史数据动态调整阈值
        this.queueThresholdHigh = (int)Math.Max(this.minWorkerCount * 2, currentAvg + (stdDev * 1.5));
        this.queueThresholdLow = (int)Math.Max(5, currentAvg - (stdDev * 0.5));

        // 确保阈值在合理范围内
        this.queueThresholdHigh = Math.Min(this.queueThresholdHigh, this.maxWorkerCount * 10);
        this.queueThresholdLow = Math.Max(this.queueThresholdLow, 1);

        // 限制阈值变化幅度，避免频繁大幅波动
        int maxChange = (int)(currentAvg * AdaptationSensitivity);
        this.queueThresholdHigh = Math.Min(this.queueThresholdHigh, currentAvg + maxChange);
        this.queueThresholdLow = Math.Max(this.queueThresholdLow, currentAvg - maxChange);
    }

    /// <summary>
    /// 定期更新统计信息.
    /// </summary>
    /// <param name="cancellationToken">取消令牌，用于请求停止任务.</param>
    /// <returns>任务完成时的任务.</returns>
    private async Task UpdateStatisticsPeriodicallyAsync(CancellationToken cancellationToken)
    {
        this.logger.LogInformation("Statistics update task started");

        try
        {
            while (!cancellationToken.IsCancellationRequested && !this.isStopping)
            {
                await Task.Delay(this.statisticsUpdateIntervalMs, cancellationToken);

                try
                {
                    await this.UpdateStatisticsAsync();
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to update statistics");
                }
            }
        }
        catch (OperationCanceledException)
        {
            this.logger.LogInformation("Statistics update task canceled");
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error in statistics update task");
        }
    }

    /// <summary>
    /// 更新统计信息.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    private async Task UpdateStatisticsAsync()
    {
        // 已停止或正在停止时不再落库：组件可能已经释放，继续写只会得到 ObjectDisposed/连接已关闭
        if (!this.isRunning || this.isStopping)
        {
            return;
        }

        lock (this.statisticsLock)
        {
            this.currentStatistics ??= new CrawlStatistics();

            // 更新全局统计信息
            this.currentStatistics.TotalUrlsDiscovered = this.scheduler.QueuedCount + this.scheduler.ProcessedCount;
            this.currentStatistics.TotalUrlsProcessed = this.scheduler.ProcessedCount;
            this.currentStatistics.ErrorCount = this.scheduler.ErrorCount;
            this.currentStatistics.SuccessCount = this.scheduler.ProcessedCount - this.scheduler.ErrorCount;

            // 304 的页也算"处理完成"，所以它是 SuccessCount 的子集（不是另一类）：
            // 想知道"这一轮真正抓到了多少新内容"，用 success - notModified
            this.currentStatistics.NotModifiedCount = Volatile.Read(ref this.notModifiedCounter);
            this.currentStatistics.LastUpdateTime = DateTime.UtcNow;
        }

        // 持久化统计信息
        try
        {
            await this.PersistStatisticsAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to persist statistics");
        }
    }

    /// <summary>
    /// 持久化统计信息.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    private async Task PersistStatisticsAsync()
    {
        lock (this.statisticsLock)
        {
            if (this.currentStatistics == null)
            {
                return;
            }
        }

        try
        {
            // 保存到存储提供器
            await this.storage.SaveStatisticsAsync(this.currentStatistics);

            // 同时更新元数据存储中的爬取状态
            if (this.metadataStore != null)
            {
                var crawlState = await this.GetCurrentCrawlStateAsync();
                crawlState.Statistics = this.currentStatistics;
                await this.metadataStore.SaveCrawlStateAsync(crawlState);
            }

            this.logger.LogDebug("Statistics persisted successfully");
        }
        catch (NotImplementedException)
        {
            // 如果存储提供器不支持保存统计信息，忽略此错误
            this.logger.LogDebug("Storage provider does not support saving statistics");
        }
    }

}
