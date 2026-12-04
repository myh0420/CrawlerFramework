using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// 引擎生命周期回归测试：启动/停止互斥、组件只释放一次、启动失败后可重试。
/// 这些行为在拆分 CrawlerEngine（1836 行）之前必须先钉住，否则拆完无法判断是否退化。
/// </summary>
public sealed class CrawlerEngineLifecycleTests
{
    private static Mock<IScheduler> IdleScheduler()
    {
        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.GetNextAsync()).ReturnsAsync((CrawlRequest?)null);
        return scheduler;
    }

    private static CrawlerEngine CreateEngine(
        IScheduler scheduler,
        IStorageProvider storage,
        IMetadataStore? metadataStore = null)
    {
        return new CrawlerEngine(
            scheduler,
            new Mock<IDownloader>().Object,
            new Mock<IParser>().Object,
            storage,
            NullLogger<CrawlerEngine>.Instance,
            metadataStore: metadataStore,
            enableAutoStop: false);
    }

    [Fact]
    public async Task StopAsync_DuringStartup_WaitsForStartupAndStopsCleanly()
    {
        // 回归用例：原来 StopAsync 只看 isRunning，启动正卡在 InitializeComponentsAsync 时
        // 停止会直接走完"关存储"，随后启动继续建工作线程，形成"存储已关、线程才起"。
        var order = new List<string>();
        var initStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var scheduler = IdleScheduler();
        scheduler.Setup(s => s.GetNextAsync())
            .Callback(() => order.Add("worker.get"))
            .ReturnsAsync((CrawlRequest?)null);

        var storage = new Mock<IStorageProvider>();
        storage.Setup(s => s.InitializeAsync())
            .Returns(async () =>
            {
                order.Add("storage.init");
                initStarted.TrySetResult();
                await releaseInit.Task.ConfigureAwait(false);
            });
        storage.Setup(s => s.ShutdownAsync())
            .Callback(() => order.Add("storage.shutdown"))
            .Returns(Task.CompletedTask);

        await using var engine = CreateEngine(scheduler.Object, storage.Object);

        var startTask = engine.StartAsync(1);
        await initStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopTask = engine.StopAsync(false);
        await Task.Delay(150);
        Assert.False(stopTask.IsCompleted, "启动尚未完成时，停止必须排队等待，而不是插进启动中途");

        releaseInit.TrySetResult();
        await startTask.WaitAsync(TimeSpan.FromSeconds(10));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(engine.IsRunning);
        Assert.Equal(CrawlerStatus.Idle, engine.CurrentStatus);
        storage.Verify(s => s.ShutdownAsync(), Times.Once);

        // 工作线程只能在存储关闭之前取任务，不能在关闭之后再取
        Assert.Contains("storage.shutdown", order);
        var lastWorkerCall = order.LastIndexOf("worker.get");
        Assert.True(
            lastWorkerCall < order.IndexOf("storage.shutdown"),
            $"工作线程不应在存储关闭后继续取任务，实际顺序：{string.Join(" -> ", order)}");
    }

    [Fact]
    public async Task StopAsync_CalledTwice_ShutsDownComponentsOnce()
    {
        var shutdownCount = 0;
        var storage = new Mock<IStorageProvider>();
        storage.Setup(s => s.InitializeAsync()).Returns(Task.CompletedTask);
        storage.Setup(s => s.ShutdownAsync())
            .Callback(() => Interlocked.Increment(ref shutdownCount))
            .Returns(Task.CompletedTask);

        await using var engine = CreateEngine(IdleScheduler().Object, storage.Object);

        await engine.StartAsync(1);

        // 两个停止并发进来：第二个应等到第一个结束、发现已停止后直接返回
        await Task.WhenAll(
            Task.Run(() => engine.StopAsync(false)),
            Task.Run(() => engine.StopAsync(false)));

        Assert.Equal(1, shutdownCount);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task DisposeAsync_DisposesStorageOnce_AndDoesNotCallSyncDispose()
    {
        // 回归用例：DisposeAsync 先按 IAsyncDisposable 释放组件，随后 Dispose() 又走一遍
        // IDisposable，等于同一个存储被释放两次。
        var asyncDisposeCount = 0;
        var syncDisposeCount = 0;

        var storageMock = new Mock<IStorageProvider>();
        storageMock.Setup(s => s.InitializeAsync()).Returns(Task.CompletedTask);

        var asyncDisposable = storageMock.As<IAsyncDisposable>();
        asyncDisposable.Setup(d => d.DisposeAsync())
            .Callback(() => Interlocked.Increment(ref asyncDisposeCount))
            .Returns(ValueTask.CompletedTask);

        var syncDisposable = storageMock.As<IDisposable>();
        syncDisposable.Setup(d => d.Dispose())
            .Callback(() => Interlocked.Increment(ref syncDisposeCount));

        var engine = CreateEngine(IdleScheduler().Object, storageMock.Object);
        await engine.StartAsync(1);
        await engine.DisposeAsync();

        Assert.Equal(1, asyncDisposeCount);
        Assert.Equal(0, syncDisposeCount);
    }

    [Fact]
    public async Task StartAsync_WhenInitializationFails_CanBeRetried()
    {
        var attempts = 0;
        var storage = new Mock<IStorageProvider>();
        storage.Setup(s => s.InitializeAsync())
            .Returns(() =>
            {
                attempts++;
                return attempts == 1 ? Task.FromException(new InvalidOperationException("连接失败")) : Task.CompletedTask;
            });
        storage.Setup(s => s.ShutdownAsync()).Returns(Task.CompletedTask);

        await using var engine = CreateEngine(IdleScheduler().Object, storage.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync(1));
        Assert.False(engine.IsRunning);
        Assert.Equal(CrawlerStatus.Error, engine.CurrentStatus);

        // 失败后必须能重新启动，而不是被"半启动"状态卡住
        await engine.StartAsync(1);
        Assert.True(engine.IsRunning);
        Assert.Equal(CrawlerStatus.Running, engine.CurrentStatus);

        await engine.StopAsync(false);
        Assert.Equal(2, attempts);
    }
}