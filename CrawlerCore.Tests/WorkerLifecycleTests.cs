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
}