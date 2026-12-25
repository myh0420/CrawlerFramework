using System.Collections.Concurrent;
using System.Net.Http;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Metrics;
using CrawlerFramework.CrawlerCore.Retry;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Metrics;

/// <summary>
/// 解析异常只允许重投一次：原来解析异常自己 AddUrlAsync 再排一遍，
/// ProcessRequestAsync 随后又走 FailAsync 的重试，同一条 URL 排两遍（与下载异常同一个病）。
/// </summary>
public sealed class ParseFailureSingleEnqueueTests
{
    [Fact]
    public async Task ParseException_IsRequeuedBySchedulerOnlyOnce_AndRecordedAsDeferred()
    {
        var (engine, scheduler, ledger) = Build(failAsyncReturns: true, retryStrategy: new AdaptiveRetryStrategy(null, 3));
        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await WaitForFailAsync(scheduler);
            await engine.StopAsync(false);
        }

        scheduler.Verify(s => s.AddUrlAsync(It.IsAny<CrawlRequest>()), Times.Never);
        scheduler.Verify(
            s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Once);

        // 重投中的解析失败也要有名有姓，否则页面上既不在成功里也不在失败里
        Assert.Equal(0, ledger.Total);
        Assert.Equal(1, ledger.DeferredTotal);
        Assert.Equal(1, ledger.GetDeferredCounts()["Parse"]);
        Assert.Contains("parse exception", ledger.GetDeferredRecent(1)[0].Message);
    }

    [Fact]
    public async Task ParseException_WhenRetryStrategySaysNo_GoesToDeadLetter()
    {
        // baseMaxRetries = 0：自适应策略直接判不可重投
        var (engine, scheduler, ledger) = Build(failAsyncReturns: false, retryStrategy: new AdaptiveRetryStrategy(null, 0));
        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await WaitForFailAsync(scheduler);
            await engine.StopAsync(false);
        }

        scheduler.Verify(s => s.AddUrlAsync(It.IsAny<CrawlRequest>()), Times.Never);
        scheduler.Verify(
            s => s.FailAsync(
                It.IsAny<CrawlRequest>(),
                It.IsAny<string>(),
                It.Is<bool>(retryable => retryable == false)),
            Times.Once);

        Assert.Equal(1, ledger.Total);
        Assert.Equal(1, ledger.GetCounts()["Parse"]);
        Assert.Equal(0, ledger.DeferredTotal);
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

    private static (CrawlerEngine Engine, Mock<IScheduler> Scheduler, RunFailureLedger Ledger) Build(
        bool failAsyncReturns,
        AdaptiveRetryStrategy retryStrategy)
    {
        const string url = "http://parse.test/page";
        var queue = new ConcurrentQueue<CrawlRequest>();
        queue.Enqueue(new CrawlRequest { Url = url, Depth = 0, Priority = 10 });

        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.GetNextAsync())
            .ReturnsAsync(() => queue.TryDequeue(out var next) ? next : null!);
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(failAsyncReturns);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = url,
                IsSuccess = true,
                StatusCode = 200,
                ContentType = "text/html",
                Content = "<html><body><p>hello</p></body></html>",
                ContentLength = 39,
            });

        var parser = new Mock<IParser>();
        parser.Setup(p => p.ParseAsync(It.IsAny<DownloadResult>()))
            .ThrowsAsync(new InvalidOperationException("parser blew up"));

        var ledger = new RunFailureLedger();
        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            parser.Object,
            new Mock<IStorageProvider>().Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false,
            failureLedger: ledger,
            retryStrategy: retryStrategy);

        return (engine, scheduler, ledger);
    }
}
