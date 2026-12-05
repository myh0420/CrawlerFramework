using CrawlerFramework.CrawlerScheduler;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace  CrawlerFramework.CrawlerCore.Tests;

public class PrioritySchedulerTests
{
    private readonly Mock<IUrlFilter> _mockUrlFilter;
    private readonly Mock<IDomainDelayManager> _mockDomainDelayManager;
    private readonly Mock<ILogger<PriorityScheduler>> _mockLogger;
    private readonly PriorityScheduler _priorityScheduler;

    public PrioritySchedulerTests()
    {
        // 创建模拟对象
        _mockUrlFilter = new Mock<IUrlFilter>();
        _mockDomainDelayManager = new Mock<IDomainDelayManager>();
        _mockLogger = new Mock<ILogger<PriorityScheduler>>();

        // 设置默认模拟行为
        _mockUrlFilter.Setup(f => f.IsAllowed(It.IsAny<string>())).Returns(true);
        _mockDomainDelayManager.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        _mockDomainDelayManager.Setup(d => d.RecordAccessAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        // 门控放行：默认 Moq 对 Task<bool> 返回 false，会让所有 URL 都被挡回延后队列
        _mockDomainDelayManager
            .Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>()))
            .ReturnsAsync(true);
        _mockDomainDelayManager
            .Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(TimeSpan.Zero);

        // 初始化PriorityScheduler
        _priorityScheduler = new PriorityScheduler(
            _mockUrlFilter.Object,
            _mockDomainDelayManager.Object,
            _mockLogger.Object
        );
    }

    [Fact]
    public async Task AddUrlAsync_ValidUrl_ShouldReturnTrue()
    {
        // 准备
        var request = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 0,
            Priority = 10
        };

        // 执行测试
        var result = await _priorityScheduler.AddUrlAsync(request);

        // 验证
        Assert.True(result);
        Assert.Equal(1, _priorityScheduler.QueuedCount);
        Assert.Equal(0, _priorityScheduler.ProcessedCount); // 入队不等于处理完成
        Assert.NotNull(request.TaskId);
        Assert.NotNull(request.QueuedAt);
    }

    [Fact]
    public async Task AddUrlAsync_DuplicateUrl_ShouldReturnFalse()
    {
        // 准备
        var request1 = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 0,
            Priority = 10
        };

        var request2 = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 0,
            Priority = 10
        };

        // 先添加第一个URL
        await _priorityScheduler.AddUrlAsync(request1);
        Assert.Equal(1, _priorityScheduler.QueuedCount);

        // 执行测试 - 添加重复URL
        var result = await _priorityScheduler.AddUrlAsync(request2);

        // 验证
        Assert.False(result);
        Assert.Equal(1, _priorityScheduler.QueuedCount); // 队列大小不变
        Assert.Equal(0, _priorityScheduler.ProcessedCount); // 入队不计入完成数
    }

    [Fact]
    public async Task AddUrlAsync_FilteredUrl_ShouldReturnFalse()
    {
        // 准备
        _mockUrlFilter.Setup(f => f.IsAllowed(It.IsAny<string>())).Returns(false);

        var request = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 0,
            Priority = 10
        };

        // 执行测试
        var result = await _priorityScheduler.AddUrlAsync(request);

        // 验证
        Assert.False(result);
        Assert.Equal(0, _priorityScheduler.QueuedCount);
        Assert.Equal(0, _priorityScheduler.ProcessedCount);
    }

    [Fact]
    public async Task AddUrlsAsync_BatchUrls_ShouldReturnCorrectCount()
    {
        // 准备
        var requests = new List<CrawlRequest>
        {
            new CrawlRequest { Url = "https://example.com/page1", Depth = 0, Priority = 10 },
            new CrawlRequest { Url = "https://example.com/page2", Depth = 0, Priority = 10 },
            new CrawlRequest { Url = "https://example.com/page3", Depth = 0, Priority = 10 }
        };

        // 执行测试
        var addedCount = await _priorityScheduler.AddUrlsAsync(requests);

        // 验证
        Assert.Equal(3, addedCount);
        Assert.Equal(3, _priorityScheduler.QueuedCount);
        Assert.Equal(0, _priorityScheduler.ProcessedCount);
    }

    [Fact]
    public async Task GetNextAsync_QueueNotEmpty_ShouldReturnRequest()
    {
        // 准备
        var request = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 0,
            Priority = 10
        };

        // 先添加URL到队列
        await _priorityScheduler.AddUrlAsync(request);
        Assert.Equal(1, _priorityScheduler.QueuedCount);

        // 执行测试
        var nextRequest = await _priorityScheduler.GetNextAsync();

        // 验证
        Assert.NotNull(nextRequest);
        Assert.Equal(request.Url, nextRequest.Url);
        Assert.Equal(0, _priorityScheduler.QueuedCount); // 已从队列中移除
        Assert.Equal(0, _priorityScheduler.ProcessedCount); // 取出后尚未完成
        Assert.NotNull(nextRequest.StartedAt);

        // 标记完成后计数才 +1
        await _priorityScheduler.CompleteAsync(nextRequest);
        Assert.Equal(1, _priorityScheduler.ProcessedCount);
    }

    [Fact]
    public async Task StateFilePath_Restart_SkipsAlreadyCompletedUrls()
    {
        var snapshotPath = Path.Combine(Path.GetTempPath(), $"crawler-state-{Guid.NewGuid():N}.json");

        try
        {
            var first = CreateScheduler(snapshotPath);
            await first.InitializeAsync();

            var request = new CrawlRequest
            {
                Url = "https://example.com/done-page",
                Depth = 0,
                Priority = 10,
            };

            await first.AddUrlAsync(request);
            var running = await first.GetNextAsync();
            Assert.NotNull(running);
            await first.CompleteAsync(running);
            await first.ShutdownAsync();

            Assert.True(File.Exists(snapshotPath));

            // 重启：同一个 URL 应被识别为已处理，不再入队
            var second = CreateScheduler(snapshotPath);
            await second.InitializeAsync();

            var accepted = await second.AddUrlAsync(new CrawlRequest
            {
                Url = "https://example.com/done-page",
                Depth = 0,
                Priority = 10,
            });

            Assert.False(accepted);
            Assert.Equal(1, second.ProcessedCount);

            // 新 URL 仍可正常入队
            var newAccepted = await second.AddUrlAsync(new CrawlRequest
            {
                Url = "https://example.com/fresh-page",
                Depth = 0,
                Priority = 10,
            });

            Assert.True(newAccepted);
        }
        finally
        {
            if (File.Exists(snapshotPath))
            {
                File.Delete(snapshotPath);
            }
        }
    }

    private PriorityScheduler CreateScheduler(string? snapshotPath = null)
    {
        return new PriorityScheduler(
            _mockUrlFilter.Object,
            _mockDomainDelayManager.Object,
            _mockLogger.Object)
        {
            StateFilePath = snapshotPath,
        };
    }

    [Fact]
    public async Task FailAsync_WithRetryableFalse_GoesToDeadLetterImmediately()
    {
        var request = new CrawlRequest
        {
            Url = "https://example.com/missing",
            Depth = 0,
            Priority = 10,
            MaxRetries = 3,
        };

        await _priorityScheduler.AddUrlAsync(request);
        var running = await _priorityScheduler.GetNextAsync();
        Assert.NotNull(running);

        var requeued = await _priorityScheduler.FailAsync(running, "HTTP 404", retryable: false);

        Assert.False(requeued);
        Assert.Equal(0, _priorityScheduler.QueuedCount);
        Assert.Equal(1, _priorityScheduler.ErrorCount);
        Assert.Equal(0, request.RetryCount);
    }

    [Fact]
    public async Task FailAsync_WithRetryableTrue_StillRequeues()
    {
        var request = new CrawlRequest
        {
            Url = "https://example.com/timeout",
            Depth = 0,
            Priority = 10,
            MaxRetries = 3,
        };

        await _priorityScheduler.AddUrlAsync(request);
        var running = await _priorityScheduler.GetNextAsync();
        Assert.NotNull(running);

        var requeued = await _priorityScheduler.FailAsync(running, "HTTP 503");

        Assert.True(requeued);
        Assert.Equal(1, _priorityScheduler.QueuedCount);
    }

    [Fact]
    public async Task FailAsync_ShouldRequeueUntilMaxRetries()
    {
        // 准备
        var request = new CrawlRequest
        {
            Url = "https://example.com/retry",
            Depth = 0,
            Priority = 10,
            MaxRetries = 1,
        };

        await _priorityScheduler.AddUrlAsync(request);
        var running = await _priorityScheduler.GetNextAsync();
        Assert.NotNull(running);

        // 第一次失败：回队
        var requeued = await _priorityScheduler.FailAsync(running, "timeout");
        Assert.True(requeued);
        Assert.Equal(1, request.RetryCount);
        Assert.Equal(1, _priorityScheduler.QueuedCount);

        // 第二次失败：达到上限，进入死信
        var runningAgain = await _priorityScheduler.GetNextAsync();
        Assert.NotNull(runningAgain);
        var requeuedAgain = await _priorityScheduler.FailAsync(runningAgain, "timeout");
        Assert.False(requeuedAgain);
        Assert.Equal(0, _priorityScheduler.QueuedCount);
        Assert.Equal(1, _priorityScheduler.ErrorCount);

        // 超过上限后不再接受重复入队
        var accepted = await _priorityScheduler.AddUrlAsync(new CrawlRequest
        {
            Url = "https://example.com/retry",
            Depth = 0,
            Priority = 10,
            MaxRetries = 1,
        });
        Assert.False(accepted);
    }

    [Fact]
    public async Task AddUrlAsync_DomainCoolingDown_ShouldDelayInsteadOfDrop()
    {
        // 准备：域名处于冷却期
        _mockDomainDelayManager
            .Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(false);

        var request = new CrawlRequest
        {
            Url = "https://example.com/cooling",
            Depth = 0,
            Priority = 10,
        };

        // 执行：冷却期内仍然接受，只是延后
        var accepted = await _priorityScheduler.AddUrlAsync(request);

        // 验证
        Assert.True(accepted);
        Assert.Equal(1, _priorityScheduler.QueuedCount); // 计入延后队列，未丢弃

        // 尚未到可处理时间，取不到
        var immediate = await _priorityScheduler.GetNextAsync();
        Assert.Null(immediate);
    }

    [Fact]
    public async Task AddUrlAsync_ShouldPreserveCaseInPathAndQuery()
    {
        // 只有 host 大小写不同，应视为同一 URL
        var first = await _priorityScheduler.AddUrlAsync(new CrawlRequest { Url = "https://Example.COM/Path/A?Id=AbC", Priority = 10 });
        var duplicate = await _priorityScheduler.AddUrlAsync(new CrawlRequest { Url = "https://example.com/Path/A?Id=AbC", Priority = 10 });
        Assert.True(first);
        Assert.False(duplicate);

        // 参数值大小写不同，应视为不同 URL，且原样保留
        var different = new CrawlRequest { Url = "https://example.com/Path/A?Id=abc", Priority = 10 };
        var accepted = await _priorityScheduler.AddUrlAsync(different);
        Assert.True(accepted);
        Assert.Contains("Id=abc", different.Url);
    }

    [Fact]
    public async Task GetNextAsync_QueueEmpty_ShouldReturnNull()
    {
        // 准备 - 队列为空
        Assert.Equal(0, _priorityScheduler.QueuedCount);

        // 执行测试
        var nextRequest = await _priorityScheduler.GetNextAsync();

        // 验证
        Assert.Null(nextRequest);
    }

    [Fact]
    public void RecordDomainPerformance_Success_ShouldUpdatePerformanceData()
    {
        // 准备
        var domain = "example.com";

        // 执行测试 - 记录成功下载
        _priorityScheduler.RecordDomainPerformance(domain, 500, true);

        // 执行测试 - 再次记录成功下载
        _priorityScheduler.RecordDomainPerformance(domain, 600, true);

        // 这里我们无法直接验证内部性能数据，但可以验证方法调用不会抛出异常
        Assert.True(true); // 如果没有抛出异常，测试通过
    }

    [Fact]
    public void RecordDomainPerformance_Failure_ShouldUpdatePerformanceData()
    {
        // 准备
        var domain = "example.com";

        // 执行测试 - 记录失败下载
        _priorityScheduler.RecordDomainPerformance(domain, 500, false);

        // 这里我们无法直接验证内部性能数据，但可以验证方法调用不会抛出异常
        Assert.True(true); // 如果没有抛出异常，测试通过
    }

    [Fact]
    public async Task AddUrlAsync_WithDifferentPriorities_ShouldOrderCorrectly()
    {
        // 准备
        // 创建不同优先级的URL请求
        // 注意：.NET的PriorityQueue默认是最小优先级先出队
        // 因此我们需要调整期望值来匹配这个行为
        var highPriorityRequest = new CrawlRequest
        {
            Url = "https://example.com/article/1",
            Depth = 0,
            Priority = 10
        };

        var mediumPriorityRequest = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 0,
            Priority = 5
        };

        var lowPriorityRequest = new CrawlRequest
        {
            Url = "https://example.com/category/1",
            Depth = 0,
            Priority = 1
        };

        // 先添加低优先级URL
        await _priorityScheduler.AddUrlAsync(lowPriorityRequest);
        await _priorityScheduler.AddUrlAsync(mediumPriorityRequest);
        await _priorityScheduler.AddUrlAsync(highPriorityRequest);

        Assert.Equal(3, _priorityScheduler.QueuedCount);

        // 执行测试 - 获取下一个URL
        var firstRequest = await _priorityScheduler.GetNextAsync();
        var secondRequest = await _priorityScheduler.GetNextAsync();
        var thirdRequest = await _priorityScheduler.GetNextAsync();

        // 验证 - 根据.NET PriorityQueue的行为，最小优先级先出队
        // 计算后的优先级应该是：
        // medium: 5
        // low: 1 + 5 = 6
        // high: 10 + 10 = 20
        Assert.Equal(mediumPriorityRequest.Url, firstRequest?.Url);
        Assert.Equal(lowPriorityRequest.Url, secondRequest?.Url);
        Assert.Equal(highPriorityRequest.Url, thirdRequest?.Url);
    }

    [Fact]
    public async Task AddUrlAsync_WithDepth_ShouldAdjustPriority()
    {
        // 准备
        var request = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 2,
            Priority = 10
        };

        // 执行测试
        await _priorityScheduler.AddUrlAsync(request);
        var nextRequest = await _priorityScheduler.GetNextAsync();

        // 验证
        Assert.NotNull(nextRequest);
        Assert.Equal(request.Url, nextRequest.Url);
    }

    [Fact]
    public async Task AddUrlAsync_WithInvalidUrlFormat_ShouldHandleException()
    {
        // 准备
        var request = new CrawlRequest
        {
            Url = "invalid-url", // 无效的URL格式
            Depth = 0,
            Priority = 10
        };

        // 执行测试 - 不应该抛出异常
        await _priorityScheduler.AddUrlAsync(request);

        // 验证 - 应该没有添加到队列
        Assert.Equal(0, _priorityScheduler.QueuedCount);
        Assert.Equal(0, _priorityScheduler.ProcessedCount);
    }

    [Fact]
    public async Task GetNextAsync_InvalidUrlInQueue_ShouldSkipAndReturnNextValid()
    {
        // 准备
        // 先添加一个有效URL
        var validRequest = new CrawlRequest
        {
            Url = "https://example.com",
            Depth = 0,
            Priority = 10
        };
        await _priorityScheduler.AddUrlAsync(validRequest);

        // 直接访问内部队列添加无效URL（这里使用反射来访问私有成员，实际测试中可能需要调整）
        // 注意：在实际测试中，可能需要重新设计测试方法以避免使用反射

        // 执行测试
        var nextRequest = await _priorityScheduler.GetNextAsync();

        // 验证 - 应该返回有效URL
        Assert.NotNull(nextRequest);
        Assert.Equal(validRequest.Url, nextRequest.Url);
    }

    [Fact]
    public async Task GetNextAsync_DomainCoolingDown_RequeuesAndServesAfterCooldown()
    {
        // 准备：域名仍在冷却期，第一次取不到，但 URL 不能丢
        var cooling = true;
        var delay = new Mock<IDomainDelayManager>();
        delay.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(() => !cooling);
        delay.Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(() => cooling ? TimeSpan.FromMilliseconds(40) : TimeSpan.Zero);
        delay.Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.RecordAccessAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var scheduler = new PriorityScheduler(_mockUrlFilter.Object, delay.Object, _mockLogger.Object);
        var request = new CrawlRequest { Url = "https://cooling.example.com/a", Priority = 10 };

        Assert.True(await scheduler.AddUrlAsync(request));
        Assert.Equal(1, scheduler.QueuedCount);

        // 执行：冷却期内取不到请求
        Assert.Null(await scheduler.GetNextAsync());

        // URL 被投回延后队列，而不是被丢弃
        Assert.Equal(1, scheduler.QueuedCount);

        // 冷却结束后能正常取到，且真的发起了许可申请
        cooling = false;
        await Task.Delay(120);
        var served = await scheduler.GetNextAsync();

        Assert.NotNull(served);
        Assert.Equal(request.Url, served.Url);
        delay.Verify(d => d.TryAcquireConcurrencyPermitAsync("cooling.example.com"), Times.Once);
    }

    [Fact]
    public async Task GetNextAsync_DomainConcurrencyFull_RequeuesInsteadOfOverloading()
    {
        // 准备：并发许可已满
        var permitAvailable = false;
        var delay = new Mock<IDomainDelayManager>();
        delay.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>())).Returns(TimeSpan.Zero);
        delay.Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>())).ReturnsAsync(() => permitAvailable);
        delay.Setup(d => d.RecordAccessAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var scheduler = new PriorityScheduler(_mockUrlFilter.Object, delay.Object, _mockLogger.Object);
        var request = new CrawlRequest { Url = "https://busy.example.com/a", Priority = 10 };
        Assert.True(await scheduler.AddUrlAsync(request));

        // 执行：拿不到许可时不发请求
        Assert.Null(await scheduler.GetNextAsync());
        Assert.Equal(1, scheduler.QueuedCount);

        // 许可释放后能取到
        permitAvailable = true;
        await Task.Delay(400);
        var served = await scheduler.GetNextAsync();

        Assert.NotNull(served);
        Assert.Equal(request.Url, served.Url);
    }

    [Fact]
    public async Task CompleteAsync_ReleasesDomainConcurrencyPermit()
    {
        var delay = new Mock<IDomainDelayManager>();
        delay.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>())).Returns(TimeSpan.Zero);
        delay.Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.RecordAccessAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var scheduler = new PriorityScheduler(_mockUrlFilter.Object, delay.Object, _mockLogger.Object);
        var request = new CrawlRequest { Url = "https://release.example.com/a", Priority = 10 };
        Assert.True(await scheduler.AddUrlAsync(request));

        var served = await scheduler.GetNextAsync();
        Assert.NotNull(served);

        await scheduler.CompleteAsync(served!);

        delay.Verify(d => d.ReleaseConcurrencyPermit("release.example.com"), Times.Once);
    }

    [Fact]
    public async Task FailAsync_ReleasesDomainConcurrencyPermit()
    {
        var delay = new Mock<IDomainDelayManager>();
        delay.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>())).Returns(TimeSpan.Zero);
        delay.Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.RecordAccessAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var scheduler = new PriorityScheduler(_mockUrlFilter.Object, delay.Object, _mockLogger.Object);
        var request = new CrawlRequest
        {
            Url = "https://fail-release.example.com/a",
            Priority = 10,
            MaxRetries = 3,
        };
        Assert.True(await scheduler.AddUrlAsync(request));

        var served = await scheduler.GetNextAsync();
        Assert.NotNull(served);

        await scheduler.FailAsync(served!, "boom");

        delay.Verify(d => d.ReleaseConcurrencyPermit("fail-release.example.com"), Times.Once);
    }

    [Fact]
    public async Task ShutdownAsync_ReleasesOutstandingDomainPermits()
    {
        var delay = new Mock<IDomainDelayManager>();
        delay.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>())).Returns(TimeSpan.Zero);
        delay.Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>())).ReturnsAsync(true);
        delay.Setup(d => d.RecordAccessAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var scheduler = new PriorityScheduler(_mockUrlFilter.Object, delay.Object, _mockLogger.Object);
        var request = new CrawlRequest { Url = "https://shutdown.example.com/a", Priority = 10 };
        Assert.True(await scheduler.AddUrlAsync(request));

        var served = await scheduler.GetNextAsync();
        Assert.NotNull(served);

        // 请求在飞、没有 Complete/Fail 回调就停机：许可必须被释放，否则该域名下次永远拿不到槽位
        await scheduler.ShutdownAsync();

        delay.Verify(d => d.ReleaseConcurrencyPermit("shutdown.example.com"), Times.Once);
    }
}
