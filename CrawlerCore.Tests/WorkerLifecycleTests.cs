using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// 工作线程生命周期与异步释放测试。
/// </summary>
public class WorkerLifecycleTests
{
    private static CrawlerEngine CreateEngine(
        Mock<IScheduler>? scheduler = null,
        IStorageProvider? storage = null)
    {
        var schedulerMock = scheduler ?? new Mock<IScheduler>();
        schedulerMock.Setup(s => s.GetNextAsync()).ReturnsAsync((CrawlRequest?)null);

        return new CrawlerEngine(
            schedulerMock.Object,
            new Mock<IDownloader>().Object,
            new Mock<IParser>().Object,
            storage ?? new Mock<IStorageProvider>().Object,
            new Mock<ILogger<CrawlerEngine>>().Object);
    }

    [Fact]
    public async Task DisposeAsync_WithoutStart_CompletesWithoutError()
    {
        var engine = CreateEngine();

        await engine.DisposeAsync();

        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task DisposeAsync_AfterStart_StopsEngine()
    {
        var engine = CreateEngine();

        await engine.StartAsync(2);
        await Task.Delay(100);

        await engine.DisposeAsync();

        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task DisposeAsync_PrefersAsyncDisposalOfComponents()
    {
        var storage = new Mock<IStorageProvider>();
        var asyncStorage = storage.As<IAsyncDisposable>();
        var engine = CreateEngine(storage: storage.Object);

        await engine.StartAsync(1);
        await engine.DisposeAsync();

        asyncStorage.Verify(s => s.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task StartAsync_WithIdleQueue_KeepsMinimumWorkersAlive()
    {
        // 队列长期为空时，缩容应停在 minWorkerCount，而不是把线程全部劝退
        var engine = CreateEngine();

        await engine.StartAsync(3);
        await Task.Delay(700);

        Assert.True(engine.IsRunning);

        await engine.DisposeAsync();
    }

    [Fact]
    public async Task AutoStop_DoesNotFireWhileLastPageIsStillInFlight()
    {
        // 队列空 ≠ 干完了：只抓一个页面时，出队那一刻队列就空了，
        // 而这一页可能还在下载/渲染。以前 auto-stop 只看队列，超时一到就停机，
        // 在途页面连同 headless 兜底一起被取消（实测把 example.com 截成壳页）。
        var scheduler = new Mock<IScheduler>();
        var request = new CrawlRequest { Url = "https://example.com/" };
        scheduler.SetupSequence(s => s.GetNextAsync())
            .ReturnsAsync(request)
            .ReturnsAsync((CrawlRequest?)null);
        scheduler.Setup(s => s.QueuedCount).Returns(0);

        var downloader = new Mock<IDownloader>();
        downloader
            .Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Returns(async () =>
            {
                // 模拟"页面还在渲染"：比 autoStopTimeout 长得多，跨过两个监控周期（5s / 10s）
                await Task.Delay(TimeSpan.FromSeconds(30));
                return new DownloadResult { Url = request.Url, IsSuccess = true, Content = "<html><body>x</body></html>" };
            });

        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            new Mock<IParser>().Object,
            new Mock<IStorageProvider>().Object,
            new Mock<ILogger<CrawlerEngine>>().Object,
            enableAutoStop: true,
            autoStopTimeout: TimeSpan.FromMilliseconds(200));

        await engine.StartAsync(1);

        // 老逻辑会在第二个监控周期（约 10s）判定"空队列超时"并停机
        await Task.Delay(TimeSpan.FromSeconds(11));

        Assert.True(engine.IsRunning);

        var stats = await engine.GetStatisticsAsync();
        Assert.Equal(1, Convert.ToInt32(stats["InFlight"]));

        await engine.DisposeAsync();
    }

    [Fact]
    public async Task AutoStop_StillFiresWhenNothingIsInFlight()
    {
        // 对照：真的没活干时，自动停止必须照旧触发，不能因为新加的 in-flight 判断卡死
        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.GetNextAsync()).ReturnsAsync((CrawlRequest?)null);
        scheduler.Setup(s => s.QueuedCount).Returns(0);

        var engine = new CrawlerEngine(
            scheduler.Object,
            new Mock<IDownloader>().Object,
            new Mock<IParser>().Object,
            new Mock<IStorageProvider>().Object,
            new Mock<ILogger<CrawlerEngine>>().Object,
            enableAutoStop: true,
            autoStopTimeout: TimeSpan.FromMilliseconds(200));

        await engine.StartAsync(1);

        // 第一个周期（5s）起计时、第二个周期（10s）判定超时
        await Task.Delay(TimeSpan.FromSeconds(11));

        Assert.False(engine.IsRunning);

        await engine.DisposeAsync();
    }
}