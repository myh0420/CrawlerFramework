// <copyright file="CrawlerEventBroadcaster.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Hubs
{
    using CrawlerFramework.CrawlerCore;
    using CrawlerFramework.CrawlerCore.Monitoring;
    using CrawlerFramework.CrawlerEntity.Events;
    using CrawlerFramework.CrawlerEntity.Models;
    using Microsoft.AspNetCore.SignalR;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 把爬虫引擎事件转发到 SignalR 的桥.
    /// 单例 + <see cref="IHubContext{THub}"/>，整个进程只订阅一次：
    /// 不再随客户端连接/断开反复订阅，也不会因为实例被事件根持有而泄漏.
    /// </summary>
    public sealed class CrawlerEventBroadcaster : IHostedService, IDisposable
    {
        private readonly CrawlerEngine crawlerEngine;

        private readonly IHubContext<CrawlerHub> hubContext;

        private readonly ILogger<CrawlerEventBroadcaster> logger;

        private readonly ActivityJournal journal;

        private bool subscribed;

        /// <summary>
        /// Initializes a new instance of the <see cref="CrawlerEventBroadcaster"/> class.
        /// </summary>
        /// <param name="crawlerEngine">爬虫引擎.</param>
        /// <param name="hubContext">Hub 上下文.</param>
        /// <param name="logger">日志记录器.</param>
        /// <param name="journal">活动环形缓冲：页面后开时靠它补出「最近活动」.</param>
        public CrawlerEventBroadcaster(
            CrawlerEngine crawlerEngine,
            IHubContext<CrawlerHub> hubContext,
            ILogger<CrawlerEventBroadcaster> logger,
            ActivityJournal journal)
        {
            this.crawlerEngine = crawlerEngine;
            this.hubContext = hubContext;
            this.logger = logger;
            this.journal = journal;
        }

        /// <summary>
        /// 应用启动时订阅引擎事件.
        /// </summary>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>异步任务.</returns>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (this.subscribed)
            {
                return Task.CompletedTask;
            }

            this.crawlerEngine.OnCrawlCompleted += this.OnCrawlCompleted;
            this.crawlerEngine.OnCrawlError += this.OnCrawlError;
            this.crawlerEngine.OnUrlDiscovered += this.OnUrlDiscovered;
            this.crawlerEngine.OnStatusChanged += this.OnStatusChanged;
            this.subscribed = true;

            this.logger.LogInformation("Crawler event broadcaster subscribed");
            return Task.CompletedTask;
        }

        /// <summary>
        /// 应用停止时退订.
        /// </summary>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>异步任务.</returns>
        public Task StopAsync(CancellationToken cancellationToken)
        {
            this.Unsubscribe();
            return Task.CompletedTask;
        }

        /// <summary>
        /// 释放订阅.
        /// </summary>
        public void Dispose() => this.Unsubscribe();

        private void Unsubscribe()
        {
            if (!this.subscribed)
            {
                return;
            }

            this.crawlerEngine.OnCrawlCompleted -= this.OnCrawlCompleted;
            this.crawlerEngine.OnCrawlError -= this.OnCrawlError;
            this.crawlerEngine.OnUrlDiscovered -= this.OnUrlDiscovered;
            this.crawlerEngine.OnStatusChanged -= this.OnStatusChanged;
            this.subscribed = false;
        }

        private async void OnCrawlCompleted(object? sender, CrawlCompletedEventArgs e)
        {
            try
            {
                this.journal.Record(new ActivityEntry(
                    DateTimeOffset.UtcNow,
                    "completed",
                    e.Url ?? string.Empty,
                    string.Empty,
                    string.Empty,
                    e.ContentLength,
                    e.DiscoveredUrls));

                await this.hubContext.Clients.All.SendAsync("CrawlCompleted", new
                {
                    Url = e.Url,
                    Depth = e.Depth,
                    ContentType = e.ContentType,
                    ContentLength = e.ContentLength,
                    DiscoveredUrlCount = e.DiscoveredUrls,
                    Timestamp = DateTime.UtcNow,
                });
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to broadcast crawl completed");
            }
        }

        private async void OnCrawlError(object? sender, CrawlErrorEventArgs e)
        {
            try
            {
                var errorType = ErrorClassifier.Classify(0, e.ErrorMessage);
                this.journal.Record(new ActivityEntry(
                    DateTimeOffset.UtcNow,
                    "error",
                    e.Url ?? string.Empty,
                    errorType,
                    e.ErrorMessage ?? string.Empty,
                    0,
                    0));

                // 只给类型和消息，不外发 StackTrace（以前是把服务端堆栈广播给所有客户端）
                await this.hubContext.Clients.All.SendAsync("CrawlError", new
                {
                    Url = e.Url,
                    Depth = e.Depth,
                    ErrorType = errorType,
                    ErrorMessage = e.ErrorMessage,
                    Timestamp = DateTime.UtcNow,
                });
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to broadcast crawl error");
            }
        }

        private async void OnUrlDiscovered(object? sender, UrlDiscoveredEventArgs e)
        {
            try
            {
                var total = e.DiscoveredUrls?.Count ?? 0;
                this.journal.Record(new ActivityEntry(
                    DateTimeOffset.UtcNow,
                    "discovered",
                    e.SourceUrl ?? string.Empty,
                    string.Empty,
                    string.Empty,
                    total,
                    e.AddedUrls));

                await this.hubContext.Clients.All.SendAsync("UrlDiscovered", new
                {
                    SourceUrl = e.SourceUrl,
                    DiscoveredUrlCount = total,
                    AddedUrls = e.AddedUrls,
                    Timestamp = DateTime.UtcNow,
                });
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to broadcast URL discovered");
            }
        }

        private async void OnStatusChanged(object? sender, CrawlerStatusChangedEventArgs e)
        {
            try
            {
                this.journal.Record(new ActivityEntry(
                    DateTimeOffset.UtcNow,
                    "status",
                    string.Empty,
                    e.PreviousStatus.ToString(),
                    e.Message ?? string.Empty,
                    0,
                    (int)e.CurrentStatus));

                await this.hubContext.Clients.All.SendAsync("StatusChanged", new
                {
                    PreviousStatus = e.PreviousStatus,
                    Status = e.CurrentStatus,
                    IsRunning = this.crawlerEngine.IsRunning,
                    Message = e.Message,
                    Timestamp = DateTime.UtcNow,
                });
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to broadcast status changed");
            }
        }
    }
}