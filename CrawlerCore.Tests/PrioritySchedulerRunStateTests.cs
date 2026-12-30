using System;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerScheduler;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// 调度器的"单轮语义"与重投预算.
/// </summary>
/// <remarks>
/// 两条以前都没接线：
/// ① <c>maxRetries=0</c> 只关掉下载器内部重试，<c>request.MaxRetries</c> 恒为 3，调度器照样重投；
/// ② <c>_urlStates</c> 整进程不清，同一进程里第二次开始会被"已完成"拒收，界面只看到"已启动、零条"。
/// </remarks>
public class PrioritySchedulerRunStateTests
{
    private readonly Mock<IUrlFilter> urlFilter = new();
    private readonly Mock<IDomainDelayManager> delayManager = new();
    private readonly Mock<ILogger<PriorityScheduler>> logger = new();
    private readonly PriorityScheduler scheduler;

    /// <summary>
    /// 初始化调度器与门控桩：放行、无间隔、许可可获取也需可释放.
    /// </summary>
    public PrioritySchedulerRunStateTests()
    {
        this.urlFilter.Setup(f => f.IsAllowed(It.IsAny<string>())).Returns(true);
        this.delayManager.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        this.delayManager.Setup(d => d.RecordAccessAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        this.delayManager
            .Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>()))
            .ReturnsAsync(true);
        this.delayManager
            .Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(TimeSpan.Zero);

        this.scheduler = new PriorityScheduler(this.urlFilter.Object, this.delayManager.Object, this.logger.Object);
    }

    /// <summary>
    /// 预算 0 = 不重投：第一次失败就进死信，站点只会被打一次.
    /// </summary>
    [Fact]
    public async Task FailAsync_ZeroBudget_DoesNotRequeue()
    {
        this.scheduler.ApplyRetryPolicy(0);
        var request = CreateRequest("https://budget.test/a");
        Assert.True(await this.scheduler.AddUrlAsync(request));

        var requeued = await this.scheduler.FailAsync(request, "timeout", retryable: true);

        Assert.False(requeued);
        Assert.Equal(0, request.RetryCount);
        Assert.Equal(1, this.scheduler.ErrorCount);
    }

    /// <summary>
    /// 预算 2 = 最多重投 2 次，第 3 次失败进死信.
    /// </summary>
    [Fact]
    public async Task FailAsync_BudgetTwo_RequeuesTwiceThenDeadLetters()
    {
        this.scheduler.ApplyRetryPolicy(2);
        var request = CreateRequest("https://budget.test/b");
        Assert.True(await this.scheduler.AddUrlAsync(request));

        Assert.True(await this.scheduler.FailAsync(request, "boom", retryable: true));
        Assert.True(await this.scheduler.FailAsync(request, "boom", retryable: true));
        Assert.False(await this.scheduler.FailAsync(request, "boom", retryable: true));

        Assert.Equal(2, request.RetryCount);
    }

    /// <summary>
    /// 没表态（null）时保持旧行为：默认 3 次.
    /// </summary>
    [Fact]
    public async Task FailAsync_NoBudget_KeepsDefaultThree()
    {
        var request = CreateRequest("https://budget.test/c");
        Assert.True(await this.scheduler.AddUrlAsync(request));

        Assert.True(await this.scheduler.FailAsync(request, "boom", retryable: true));
        Assert.True(await this.scheduler.FailAsync(request, "boom", retryable: true));
        Assert.True(await this.scheduler.FailAsync(request, "boom", retryable: true));
        Assert.False(await this.scheduler.FailAsync(request, "boom", retryable: true));
    }

    /// <summary>
    /// 负数预算按 0 处理，不会变成"负预算等于更多次".
    /// </summary>
    [Fact]
    public async Task ApplyRetryPolicy_Negative_ClampedToZero()
    {
        this.scheduler.ApplyRetryPolicy(-3);
        var request = CreateRequest("https://budget.test/d");
        Assert.True(await this.scheduler.AddUrlAsync(request));

        Assert.False(await this.scheduler.FailAsync(request, "boom", retryable: true));
    }

    /// <summary>
    /// 清空上一轮后，同一个 URL 能重新入队；不清就一直是"已完成".
    /// </summary>
    [Fact]
    public async Task ResetRunState_AfterComplete_AllowsSameUrlAgain()
    {
        var first = CreateRequest("https://run.test/same");
        Assert.True(await this.scheduler.AddUrlAsync(first));
        await this.scheduler.CompleteAsync(first);

        Assert.False(await this.scheduler.AddUrlAsync(CreateRequest("https://run.test/same")));

        this.scheduler.ResetRunState();

        Assert.True(await this.scheduler.AddUrlAsync(CreateRequest("https://run.test/same")));
    }

    /// <summary>
    /// 页数预算也按轮算：清空后新一轮可以继续吃同样的额度.
    /// </summary>
    [Fact]
    public async Task ResetRunState_ClearsAcceptedPageBudget()
    {
        this.scheduler.SetMaxPages(1);

        Assert.True(await this.scheduler.AddUrlAsync(CreateRequest("https://run.test/p1")));
        Assert.False(await this.scheduler.AddUrlAsync(CreateRequest("https://run.test/p2")));

        this.scheduler.ResetRunState();

        Assert.True(await this.scheduler.AddUrlAsync(CreateRequest("https://run.test/p2")));
    }

    private static CrawlRequest CreateRequest(string url) => new()
    {
        Url = url,
        Depth = 0,
        Priority = 10,
    };
}
