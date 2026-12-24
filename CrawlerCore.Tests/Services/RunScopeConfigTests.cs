// <copyright file="RunScopeConfigTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using PriorityScheduler = CrawlerFramework.CrawlerScheduler.PriorityScheduler;

/// <summary>
/// 请求体里的"运行范围"限制（页数预算 / 每域名并发 / 域名白名单）是否真的落到实现里.
/// </summary>
/// <remarks>
/// 这三个字段原来都是死配置：页数上限引擎侧没有判据、每域名并发只从 appsettings 读、
/// 白名单只在依赖注入启动时载入一次。实测"请求体里把每域名并发设成 1，仍然跑出 8 个并发"。
/// </remarks>
public class RunScopeConfigTests
{
    private readonly Mock<IUrlFilter> urlFilter = new ();
    private readonly Mock<IDomainDelayManager> delayManager = new ();
    private readonly PriorityScheduler scheduler;

    public RunScopeConfigTests()
    {
        this.urlFilter.Setup(f => f.IsAllowed(It.IsAny<string>())).Returns(true);
        this.delayManager.Setup(d => d.CanProcessAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        this.delayManager.Setup(d => d.GetRemainingDelay(It.IsAny<string>(), It.IsAny<string>())).Returns(TimeSpan.Zero);
        this.delayManager.Setup(d => d.TryAcquireConcurrencyPermitAsync(It.IsAny<string>())).ReturnsAsync(true);

        this.scheduler = new PriorityScheduler(
            this.urlFilter.Object,
            this.delayManager.Object,
            new Mock<ILogger<PriorityScheduler>>().Object);
    }

    /// <summary>
    /// 页数预算到顶之后不再接受新 URL.
    /// </summary>
    [Fact]
    public async Task SetMaxPages_StopsAcceptingBeyondBudget()
    {
        this.scheduler.SetMaxPages(3);

        int accepted = 0;
        for (int i = 1; i <= 6; i++)
        {
            if (await this.scheduler.AddUrlAsync(new CrawlRequest { Url = $"https://example.com/p{i}", Depth = 0 }))
            {
                accepted++;
            }
        }

        Assert.Equal(3, accepted);
        Assert.Equal(3, this.scheduler.QueuedCount);
    }

    /// <summary>
    /// 页数预算不限制已接受的重复 URL：去重先于预算判断，重复 URL 不白吃名额.
    /// </summary>
    [Fact]
    public async Task SetMaxPages_DuplicateUrlDoesNotConsumeBudget()
    {
        this.scheduler.SetMaxPages(2);

        Assert.True(await this.scheduler.AddUrlAsync(new CrawlRequest { Url = "https://example.com/a", Depth = 0 }));
        Assert.False(await this.scheduler.AddUrlAsync(new CrawlRequest { Url = "https://example.com/a", Depth = 0 }));
        Assert.True(await this.scheduler.AddUrlAsync(new CrawlRequest { Url = "https://example.com/b", Depth = 0 }));
        Assert.False(await this.scheduler.AddUrlAsync(new CrawlRequest { Url = "https://example.com/c", Depth = 0 }));
    }

    /// <summary>
    /// maxPages 传 0 表示不限制.
    /// </summary>
    [Fact]
    public async Task SetMaxPages_ZeroMeansUnlimited()
    {
        this.scheduler.SetMaxPages(0);

        int accepted = 0;
        for (int i = 1; i <= 5; i++)
        {
            if (await this.scheduler.AddUrlAsync(new CrawlRequest { Url = $"https://example.com/q{i}", Depth = 0 }))
            {
                accepted++;
            }
        }

        Assert.Equal(5, accepted);
    }

    /// <summary>
    /// 白名单/黑名单传空数组时表示"沿用现有规则"，不能清空.
    /// </summary>
    [Fact]
    public void ApplyUrlFilter_EmptyArrays_DoesNotResetRules()
    {
        this.scheduler.ApplyUrlFilter([], []);

        this.urlFilter.Verify(
            f => f.LoadDomainsConfig(It.IsAny<string[]>(), It.IsAny<string[]>()),
            Times.Never);
    }

    /// <summary>
    /// 白名单/黑名单非空时按本轮配置重置.
    /// </summary>
    [Fact]
    public void ApplyUrlFilter_NonEmpty_ResetsRules()
    {
        string[] allowed = ["example.com"];
        string[] blocked = ["/private/"];

        this.scheduler.ApplyUrlFilter(allowed, blocked);

        this.urlFilter.Verify(f => f.LoadDomainsConfig(allowed, blocked), Times.Once);
    }

    /// <summary>
    /// 每域名并发上限要下发到门控.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void SetPerDomainConcurrency_ForwardsToDelayManager(int maxConcurrency)
    {
        this.scheduler.SetPerDomainConcurrency(maxConcurrency);

        this.delayManager.Verify(d => d.SetDefaultMaxConcurrency(maxConcurrency), Times.Once);
    }

    /// <summary>
    /// 门控按新上限放行：设成 1 之后同域名只允许一个并发.
    /// </summary>
    [Fact]
    public async Task SetDefaultMaxConcurrency_LimitsPermitsPerDomain()
    {
        var manager = new SimpleDomainDelayManager();
        manager.SetDefaultMaxConcurrency(1);

        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("example.com"));
        Assert.False(await manager.TryAcquireConcurrencyPermitAsync("example.com"));
        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("other.com"));

        manager.ReleaseConcurrencyPermit("example.com");
        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("example.com"));
    }

    /// <summary>
    /// 非法值收敛：0 和负数按 1，超大值按 64 封顶，不能变成"放开".
    /// </summary>
    [Fact]
    public async Task SetDefaultMaxConcurrency_ClampsBadValues()
    {
        var manager = new SimpleDomainDelayManager();
        manager.SetDefaultMaxConcurrency(0);

        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("a.example"));
        Assert.False(await manager.TryAcquireConcurrencyPermitAsync("a.example"));

        manager.SetDefaultMaxConcurrency(10_000);
        int granted = 0;
        for (int i = 0; i < 100; i++)
        {
            if (await manager.TryAcquireConcurrencyPermitAsync("b.example"))
            {
                granted++;
            }
        }

        Assert.Equal(64, granted);
        Assert.Equal(64, manager.GetCurrentConcurrency("b.example"));
    }

    /// <summary>
    /// 请求体里的 requestDelay 要真的改变域名门控的最小间隔.
    /// </summary>
    [Fact]
    public async Task SetDefaultRequestDelay_SlowsDownGate()
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.Zero, 2);

        // 关闭限速时同一域名连续两次都能立刻拿到许可
        Assert.True(manager.TryReserveSlot("slow.example", "default").Granted);

        var effective = manager.SetDefaultRequestDelay(TimeSpan.FromMilliseconds(600));
        manager.ReleaseConcurrencyPermit("slow.example");

        Assert.Equal(TimeSpan.FromMilliseconds(600), effective);

        // 刚放行过，600ms 内的第二次必须被挡下
        var decision = manager.TryReserveSlot("slow.example", "default");
        Assert.False(decision.Granted);
        Assert.True(decision.Remaining > TimeSpan.Zero);
    }

    /// <summary>
    /// 只收紧不放松：请求体给的间隔比现值小（含 0）时保持现值，不能把限速放宽.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    public void SetDefaultRequestDelay_NeverLoosens(int requestedMs)
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.FromSeconds(2), 2);

        var effective = manager.SetDefaultRequestDelay(TimeSpan.FromMilliseconds(requestedMs));

        Assert.Equal(TimeSpan.FromSeconds(2), effective);
    }

    /// <summary>
    /// 钳位与非法值：低于 100ms 抬到 100ms，超过 10s 压到 10s，负值视为"没填".
    /// </summary>
    [Theory]
    [InlineData(-5, 0)]
    [InlineData(10, 100)]
    [InlineData(60_000, 10_000)]
    public void SetDefaultRequestDelay_Clamps(int requestedMs, int expectedMs)
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.Zero, 2);

        var effective = manager.SetDefaultRequestDelay(TimeSpan.FromMilliseconds(requestedMs));

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), effective);
    }

    /// <summary>
    /// 调度器把请求体间隔转给门控，并返回实际生效值.
    /// </summary>
    [Fact]
    public void SetDefaultRequestDelay_ForwardsToDelayManager()
    {
        var requested = TimeSpan.FromMilliseconds(750);
        this.delayManager.Setup(d => d.SetDefaultRequestDelay(requested)).Returns(TimeSpan.FromSeconds(1));

        var effective = this.scheduler.SetDefaultRequestDelay(requested);

        this.delayManager.Verify(d => d.SetDefaultRequestDelay(requested), Times.Once);
        Assert.Equal(TimeSpan.FromSeconds(1), effective);
    }
}
