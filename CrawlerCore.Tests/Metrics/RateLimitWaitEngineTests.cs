using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Metrics;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Metrics;

/// <summary>
/// 429 之后必须留下"在等这个域名冷却"的登记，而不是只在日志里说一句。
/// </summary>
public sealed class RateLimitWaitEngineTests
{
    [Fact]
    public async Task Http429_RegistersDomainWaitWithRetryAfter()
    {
        var registry = new RateLimitWaitRegistry();
        var scheduler = new Mock<IScheduler>();
        var queue = new ConcurrentQueue<CrawlRequest>();
        queue.Enqueue(new CrawlRequest { Url = "http://slow.test/page", Depth = 0, Priority = 10 });

        scheduler.Setup(s => s.GetNextAsync())
            .ReturnsAsync(() => queue.TryDequeue(out var next) ? next : null!);
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(true);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "http://slow.test/page",
                IsSuccess = false,
                StatusCode = 429,
                ErrorType = "RateLimited",
                ErrorMessage = "Too Many Requests",
                RetryAfterSeconds = 7,
            });

        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            new Mock<IParser>().Object,
            new Mock<IStorageProvider>().Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false,
            rateLimitWaits: registry);

        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await WaitForFailAsync(scheduler);
            await engine.StopAsync(false);
        }

        var wait = Assert.Single(registry.Snapshot());
        Assert.Equal("slow.test", wait.Domain);
        Assert.Equal(7, wait.RetryAfterSeconds);
        Assert.True(wait.RemainingSeconds > 0);
    }

    [Fact]
    public async Task NonRateLimitedFailure_DoesNotRegisterWait()
    {
        var registry = new RateLimitWaitRegistry();
        var scheduler = new Mock<IScheduler>();
        var queue = new ConcurrentQueue<CrawlRequest>();
        queue.Enqueue(new CrawlRequest { Url = "http://slow.test/page", Depth = 0, Priority = 10 });

        scheduler.Setup(s => s.GetNextAsync())
            .ReturnsAsync(() => queue.TryDequeue(out var next) ? next : null!);
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(false);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "http://slow.test/page",
                IsSuccess = false,
                StatusCode = 500,
                ErrorType = "Http",
                ErrorMessage = "boom",
            });

        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            new Mock<IParser>().Object,
            new Mock<IStorageProvider>().Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false,
            rateLimitWaits: registry);

        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await WaitForFailAsync(scheduler);
            await engine.StopAsync(false);
        }

        // 500 不是限速，别往"限速等待中"里塞噪声
        Assert.Empty(registry.Snapshot());
    }

    private static async Task WaitForFailAsync(Mock<IScheduler> scheduler)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            if (scheduler.Invocations.Any(i => i.Method.Name == nameof(IScheduler.FailAsync)))
            {
                await Task.Delay(200);
                return;
            }
        }
    }
}
