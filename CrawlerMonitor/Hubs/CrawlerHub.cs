// <copyright file="CrawlerHub.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Hubs
{
    using CrawlerFramework.CrawlerCore;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerEntity.Enums;
    using Microsoft.AspNetCore.SignalR;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 爬虫监控中心.
    /// 只负责“客户端连上来之后能问什么、能做什么”，
    /// 事件广播交给 <see cref="CrawlerEventBroadcaster"/>（单例，只订阅一次）.
    /// </summary>
    public class CrawlerHub : Hub
    {
        /// <summary>
        /// 爬虫引擎.
        /// </summary>
        private readonly CrawlerEngine crawlerEngine;

        /// <summary>
        /// 日志记录器.
        /// </summary>
        private readonly ILogger<CrawlerHub> logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="CrawlerHub"/> class.
        /// Hub 是“每个连接一个实例”，所以这里绝对不能订阅引擎事件，
        /// 否则每连一次就多一份订阅：通知重复、连接结束后实例还被事件根持有.
        /// </summary>
        /// <param name="crawlerEngine">爬虫引擎.</param>
        /// <param name="logger">日志记录器.</param>
        public CrawlerHub(CrawlerEngine crawlerEngine, ILogger<CrawlerHub> logger)
        {
            this.crawlerEngine = crawlerEngine;
            this.logger = logger;
        }

        /// <summary>
        /// 客户端连接事件处理程序.
        /// </summary>
        /// <returns>异步任务.</returns>
        public override async Task OnConnectedAsync()
        {
            this.logger.LogInformation("Client connected: {ConnectionId}", this.Context.ConnectionId);

            // 发送当前状态给新连接的客户端（前端字段与这里保持一致：status / isRunning）
            await this.Clients.Caller.SendAsync("StatusChanged", new
            {
                Status = this.crawlerEngine.CurrentStatus,
                IsRunning = this.crawlerEngine.IsRunning,
                PreviousStatus = CrawlerStatus.Idle,
                Message = "Client connected",
                Timestamp = DateTime.UtcNow,
            });

            await base.OnConnectedAsync();
        }

        /// <summary>
        /// 客户端断开连接事件处理程序.
        /// </summary>
        /// <param name="exception">异常信息.</param>
        /// <returns>异步任务.</returns>
        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            this.logger.LogInformation("Client disconnected: {ConnectionId}", this.Context.ConnectionId);
            await base.OnDisconnectedAsync(exception);
        }

        /// <summary>
        /// 请求当前状态事件处理程序.
        /// </summary>
        /// <returns>异步任务.</returns>
        public async Task RequestCurrentStatus()
        {
            var statistics = await this.crawlerEngine.GetStatisticsAsync();
            var crawlState = await this.crawlerEngine.GetCurrentCrawlStateAsync();

            await this.Clients.Caller.SendAsync("CurrentStatus", new
            {
                Status = this.crawlerEngine.CurrentStatus,
                IsRunning = this.crawlerEngine.IsRunning,
                Uptime = this.crawlerEngine.Uptime.TotalMinutes,
                JobId = this.crawlerEngine.CurrentJobId,
                Statistics = statistics,
                CrawlState = crawlState,
            });
        }

        /// <summary>
        /// 控制爬虫事件处理程序.
        /// </summary>
        /// <param name="action">控制操作（start/stop/pause/resume）.</param>
        /// <returns>异步任务.</returns>
        public async Task ControlCrawler(string action)
        {
            try
            {
                switch ((action ?? string.Empty).ToLowerInvariant())
                {
                    case "start":
                        var crawlConfig = new AdvancedCrawlConfiguration
                        {
                            MaxConcurrentTasks = 5,
                            MaxDepth = 2,
                            SeedUrls = ["https://example.com"],
                            RetryPolicy = new RetryPolicy { MaxRetries = 3, InitialDelay = TimeSpan.FromMilliseconds(1000) },
                        };
                        await this.crawlerEngine.StartAsync(crawlConfig);
                        await this.Clients.Caller.SendAsync(
                            "ControlResult",
                            new { Success = true, Message = "Crawler started with default configuration" });
                        break;

                    case "stop":
                        await this.crawlerEngine.StopAsync();
                        await this.Clients.Caller.SendAsync(
                            "ControlResult",
                            new { Success = true, Message = "Crawler stopped" });
                        break;

                    case "pause":
                        await this.crawlerEngine.PauseAsync();
                        await this.Clients.Caller.SendAsync(
                            "ControlResult",
                            new { Success = true, Message = "Crawler paused" });
                        break;

                    case "resume":
                        await this.crawlerEngine.ResumeAsync();
                        await this.Clients.Caller.SendAsync(
                            "ControlResult",
                            new { Success = true, Message = "Crawler resumed" });
                        break;

                    default:
                        await this.Clients.Caller.SendAsync(
                            "ControlResult",
                            new { Success = false, Message = $"Unknown action: {action}" });
                        break;
                }
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to execute control action: {Action}", action);
                await this.Clients.Caller.SendAsync(
                    "ControlResult",
                    new { Success = false, Message = ex.Message });
            }
        }
    }
}