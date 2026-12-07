// <copyright file="SimpleDomainDelayManagerTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Threading;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// <see cref="SimpleDomainDelayManager"/> 的限速与并发许可测试.
/// </summary>
public class SimpleDomainDelayManagerTests
{
    /// <summary>
    /// 未访问过的域名立即可处理.
    /// </summary>
    [Fact]
    public async Task CanProcessAsync_UnknownDomain_ReturnsTrue()
    {
        var manager = new SimpleDomainDelayManager();

        Assert.True(await manager.CanProcessAsync("fresh.example.com"));
        Assert.Equal(TimeSpan.Zero, manager.GetRemainingDelay("fresh.example.com", "default"));
    }

    /// <summary>
    /// Configure 设置的间隔对未单独配置的域名生效，冷却期内不可处理.
    /// </summary>
    [Fact]
    public async Task Configure_AppliesDefaultDelayToAllDomains()
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.FromMilliseconds(300), 2);

        await manager.RecordAccessAsync("a.example.com");

        Assert.False(await manager.CanProcessAsync("a.example.com"));
        var remaining = manager.GetRemainingDelay("a.example.com", "default");
        Assert.True(remaining > TimeSpan.Zero);
        Assert.True(remaining <= TimeSpan.FromMilliseconds(300));

        // 另一个域名不受影响，限速是按域名隔离的
        Assert.True(await manager.CanProcessAsync("b.example.com"));
    }

    /// <summary>
    /// 非法的配置值退回安全默认值，避免配置成 0 之后完全不限速或永久阻塞.
    /// </summary>
    [Fact]
    public async Task Configure_InvalidValues_FallBackToSafeDefaults()
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.Zero, 0);

        // 并发上限退回 1：第二个许可拿不到
        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("c.example.com"));
        Assert.False(await manager.TryAcquireConcurrencyPermitAsync("c.example.com"));

        // 0 秒是"关闭每域名限速"的显式开关，不是非法值：访问过也立刻可处理
        await manager.RecordAccessAsync("c.example.com");
        Assert.True(await manager.CanProcessAsync("c.example.com"));
    }

    /// <summary>
    /// 并发许可按域名上限发放，释放后可以再拿.
    /// </summary>
    [Fact]
    public async Task ConcurrencyPermit_RespectsConfiguredLimit()
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.FromMilliseconds(10), 2);

        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("d.example.com"));
        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("d.example.com"));

        // 第三个超出上限
        Assert.False(await manager.TryAcquireConcurrencyPermitAsync("d.example.com"));
        Assert.Equal(2, manager.GetCurrentConcurrency("d.example.com"));

        manager.ReleaseConcurrencyPermit("d.example.com");

        Assert.Equal(1, manager.GetCurrentConcurrency("d.example.com"));
        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("d.example.com"));

        // 不同域名各自独立计数
        Assert.Equal(0, manager.GetCurrentConcurrency("e.example.com"));
        Assert.True(await manager.TryAcquireConcurrencyPermitAsync("e.example.com"));
    }

    /// <summary>
    /// 释放多余的许可不会把计数压成负数.
    /// </summary>
    [Fact]
    public void ReleaseConcurrencyPermit_WithoutAcquire_StaysNonNegative()
    {
        var manager = new SimpleDomainDelayManager();

        manager.ReleaseConcurrencyPermit("f.example.com");

        Assert.Equal(0, manager.GetCurrentConcurrency("f.example.com"));
    }

    /// <summary>
    /// 原子门控：首次放行即记录访问时间，紧接着的请求被拒并给出剩余时间.
    /// </summary>
    [Fact]
    public void TryReserveSlot_SecondCallWithinDelay_DeniedWithRemaining()
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.FromMilliseconds(300), 4);

        var first = manager.TryReserveSlot("g.example.com", "default");
        Assert.True(first.Granted);
        Assert.Equal(TimeSpan.Zero, first.Remaining);

        var second = manager.TryReserveSlot("g.example.com", "default");
        Assert.False(second.Granted);
        Assert.True(second.Remaining > TimeSpan.Zero);
        Assert.True(second.Remaining <= TimeSpan.FromMilliseconds(300));

        // 域名之间互不影响
        Assert.True(manager.TryReserveSlot("h.example.com", "default").Granted);
    }

    /// <summary>
    /// 原子门控：多线程同时抢同一域名，只有第一个放行（旧的 查冷却+记录访问 两步写法会全部放行）.
    /// </summary>
    [Fact]
    public void TryReserveSlot_ConcurrentCallers_OnlyOneGranted()
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.FromMilliseconds(500), 8);

        var granted = 0;
        var results = new bool[16];

        Parallel.For(0, results.Length, i =>
        {
            var decision = manager.TryReserveSlot("i.example.com", "default");
            results[i] = decision.Granted;
            if (decision.Granted)
            {
                Interlocked.Increment(ref granted);
            }
        });

        Assert.Equal(1, granted);
    }
}