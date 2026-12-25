using System.Collections.Concurrent;
using System.IO;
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
/// 存储阶段失败：原来一路冒到最外层 catch（只有 ex.Message、没有分类、不进账本），
/// 页面上表现成"处理数不动、失败数不动"。现在与下载/解析同形：FailAsync 单点决策 + 账本分栏。
/// </summary>
public sealed class StorageFailureVisibilityTests
{
    [Fact]
    public async Task StorageException_IsRequeuedAndRecordedAsStorageDeferred()
    {
        var (engine, scheduler, ledger) = Build(failAsyncReturns: true);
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

        Assert.Equal(0, ledger.Total);
        Assert.Equal(1, ledger.DeferredTotal);
        Assert.Equal(1, ledger.GetDeferredCounts()["Storage"]);
        Assert.Contains("storage exception", ledger.GetDeferredRecent(1)[0].Message);
    }

    [Fact]
    public async Task StorageException_WhenRetriesExhausted_GoesToDeadLetterAsStorage()
    {
        var (engine, scheduler, ledger) = Build(failAsyncReturns: false);
        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await WaitForFailAsync(scheduler);
            await engine.StopAsync(false);
        }

        Assert.Equal(1, ledger.Total);
        Assert.Equal(1, ledger.GetCounts()["Storage"]);

        // 关键：不能被归成 Unknown —— Storage 必须进分类白名单，否则"存储失败"在统计里显示"未知"
        Assert.False(ledger.GetCounts().ContainsKey("Unknown"));
    }

    [Fact]
    public async Task StoragePermissionDenied_IsReportedAsNonRetryable()
    {
        // 权限拒绝是确定性失败：不能报可重投，否则一个页面会把重试预算烧完、白打站点 4 次
        var storage = () => new UnauthorizedAccessException("Access to the path is denied.");
        var (engine, scheduler, ledger) = Build(failAsyncReturns: false, storageException: storage);

        bool? reportedRetryable = null;
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<CrawlRequest, string, bool>((_, _, retryable) => reportedRetryable = retryable)
            .ReturnsAsync(false);

        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await WaitForFailAsync(scheduler);
            await engine.StopAsync(false);
        }

        Assert.False(reportedRetryable);
        Assert.Equal(1, ledger.Total);

        // 原因里要留下判定标注，日志/账本上一眼能看出为什么没重试
        Assert.Contains("permanent", ledger.GetRecent(1)[0].Message);
    }

    [Fact]
    public async Task StorageTransientIOException_IsStillReportedAsRetryable()
    {
        // 句柄占用这类瞬时故障必须留重投机会，不能被上一批的收紧误伤
        var storage = () => new IOException("The process cannot access the file because it is being used by another process.");
        var (engine, scheduler, _) = Build(failAsyncReturns: true, storageException: storage);

        bool? reportedRetryable = null;
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<CrawlRequest, string, bool>((_, _, retryable) => reportedRetryable = retryable)
            .ReturnsAsync(true);

        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await WaitForFailAsync(scheduler);
            await engine.StopAsync(false);
        }

        Assert.True(reportedRetryable);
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
        Func<Exception>? storageException = null)
    {
        const string url = "http://storage.test/page";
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
            .ReturnsAsync(new ParseResult
            {
                Url = url,
                Title = "t",
                Content = "hello",
                ContentType = "text/html",
            });

        var storage = new Mock<IStorageProvider>();

        // 默认用普通 IOException（HResult=COR_E_IO，判瞬时）；磁盘满的 0x80070070 另有单测覆盖
        storage.Setup(s => s.SaveAsync(It.IsAny<CrawlResult>()))
            .ThrowsAsync(storageException?.Invoke() ?? new IOException("sharing violation"));

        var ledger = new RunFailureLedger();
        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            parser.Object,
            storage.Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false,
            failureLedger: ledger);

        return (engine, scheduler, ledger);
    }
}
