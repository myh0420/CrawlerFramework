// <copyright file="WorkerPoolTunerTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// 工作线程池伸缩判据的测试.
/// </summary>
/// <remarks>
/// 这些断言对应三处实测撞出来的边界：配 2 个并发被扩到 CPU×4、20 条晚到种子永不扩容、
/// 队列见底但还有在途请求就砍线程。三条以前都没法断言，只能靠起引擎等 5 秒采样去看日志。
/// </remarks>
public class WorkerPoolTunerTests
{
    /// <summary>
    /// 20 条晚到种子 + 2 个并发要求，应该扩到 2 个线程.
    /// </summary>
    /// <remarks>
    /// 修复前这里不扩：判据是"队列 &gt; 固定阈值 50"，20 条永远够不着，
    /// 于是线程池缩到 1 之后就再也长不回去（第 54 项 E2E 里两次踩到）。
    /// </remarks>
    [Fact]
    public void Decide_LateSmallBatch_StillGrowsToConfiguredLimit()
    {
        var decision = WorkerPoolTuner.Decide(
            queueLength: 20,
            currentWorkers: 1,
            minWorkers: 1,
            maxWorkers: 2,
            queueThresholdHigh: 50,
            queueThresholdLow: 10,
            inFlight: 1,
            lowQueueStreak: 0);

        Assert.Equal(1, decision.GrowBy);
        Assert.Equal(0, decision.ShrinkBy);
        Assert.Equal(0, decision.NextLowQueueStreak);
        Assert.NotNull(decision.Reason);
        Assert.Contains("每个 20 条", decision.Reason);
    }

    /// <summary>
    /// 每线程积压不足 4 条时不扩：避免为两三条请求多起一个线程.
    /// </summary>
    [Fact]
    public void Decide_ThinBacklog_DoesNotGrow()
    {
        var decision = WorkerPoolTuner.Decide(3, 1, 1, 64, 50, 10, 0, 0);

        Assert.Equal(WorkerPoolDecision.None, decision);
    }

    /// <summary>
    /// 配置的并发数就是硬上限，队列堆到 300 条也不许越.
    /// </summary>
    /// <remarks>
    /// 修复前 <c>maxWorkerCount</c> 写死 <c>Environment.ProcessorCount * 4</c>，
    /// 配 2 个并发会被扩到 6 个以上，<c>maxConcurrentTasks</c> 只是"初始线程数"。
    /// </remarks>
    [Fact]
    public void Decide_ConfiguredConcurrencyIsHardCeiling()
    {
        var decision = WorkerPoolTuner.Decide(300, 2, 1, 2, 50, 10, 8, 0);

        Assert.Equal(0, decision.GrowBy);
        Assert.Equal(0, decision.ShrinkBy);
    }

    /// <summary>
    /// 单个采样周期最多加 4 个线程，不会一次拉起几十个.
    /// </summary>
    [Fact]
    public void Decide_GrowPerTickIsCapped()
    {
        var decision = WorkerPoolTuner.Decide(300, 2, 1, 64, 50, 10, 8, 0);

        Assert.Equal(WorkerPoolTuner.MaxGrowPerTick, decision.GrowBy);
    }

    /// <summary>
    /// 积压暴涨但剩余空间只有 1 个线程时，按剩余空间加.
    /// </summary>
    [Fact]
    public void Decide_GrowIsLimitedByRemainingHeadroom()
    {
        var decision = WorkerPoolTuner.Decide(300, 3, 1, 4, 50, 10, 8, 0);

        Assert.Equal(1, decision.GrowBy);
    }

    /// <summary>
    /// 队列见底但还有在途请求，不许缩容.
    /// </summary>
    /// <remarks>
    /// 修复前缩容只看队列长度：队列空但在途 2 个时照样砍线程，
    /// 剩下的页面只能单线程跑完（域名冷却下这可能是几十秒）。
    /// </remarks>
    [Fact]
    public void Decide_IdleQueueWithInFlightWork_DoesNotShrink()
    {
        var decision = WorkerPoolTuner.Decide(0, 2, 1, 8, 50, 10, inFlight: 2, lowQueueStreak: 5);

        Assert.Equal(0, decision.ShrinkBy);
        Assert.Equal(0, decision.NextLowQueueStreak);
    }

    /// <summary>
    /// 队列偏低首次采样只记数，不动手（滞回第一拍）.
    /// </summary>
    [Fact]
    public void Decide_FirstLowSampleOnlyCounts()
    {
        var decision = WorkerPoolTuner.Decide(0, 2, 1, 8, 50, 10, 0, 0);

        Assert.Equal(0, decision.ShrinkBy);
        Assert.Equal(1, decision.NextLowQueueStreak);
    }

    /// <summary>
    /// 连续两次偏低才缩容，缩 1 个.
    /// </summary>
    [Fact]
    public void Decide_SecondLowSampleShrinks()
    {
        var decision = WorkerPoolTuner.Decide(0, 2, 1, 8, 50, 10, 0, 1);

        Assert.Equal(1, decision.ShrinkBy);
        Assert.Equal(0, decision.NextLowQueueStreak);
        Assert.NotNull(decision.Reason);
    }

    /// <summary>
    /// 单周期缩容最多 2 个.
    /// </summary>
    [Fact]
    public void Decide_ShrinkPerTickIsCapped()
    {
        var decision = WorkerPoolTuner.Decide(0, 8, 1, 8, 50, 10, 0, 2);

        Assert.Equal(WorkerPoolTuner.MaxShrinkPerTick, decision.ShrinkBy);
    }

    /// <summary>
    /// 已经在下限就不再缩.
    /// </summary>
    [Fact]
    public void Decide_AtMinimum_DoesNotShrink()
    {
        var decision = WorkerPoolTuner.Decide(0, 1, 1, 8, 50, 10, 0, 9);

        Assert.Equal(0, decision.ShrinkBy);
    }

    /// <summary>
    /// 缩容不影响"咯一下"的扩容：队列重新堆起来就立刻扩，不需要等滞回清零.
    /// </summary>
    [Fact]
    public void Decide_BacklogAfterIdle_GrowsImmediately()
    {
        var decision = WorkerPoolTuner.Decide(40, 1, 1, 4, 50, 10, 0, 1);

        Assert.Equal(2, decision.GrowBy);
    }

    /// <summary>
    /// 历史全是 0（刚启动、还没加种子）时，高阈值不许被压成 0.
    /// </summary>
    /// <remarks>
    /// 修复前：平均值为 0 → 允许变化幅度 <c>(int)(0 * 0.3) = 0</c> → 高阈值被 <c>Math.Min</c>
    /// 压成 0，而"队列 &gt; 高阈值"对任何非空队列都成立，等于把这道闸门拆掉；
    /// 同时低阈值还是 5，出现"低阈值 &gt; 高阈值"的自相矛盾区间。
    /// </remarks>
    [Fact]
    public void TryComputeThresholds_AllZeroHistory_KeepsUsableFloor()
    {
        var history = Enumerable.Repeat(0, WorkerPoolTuner.MinHistoryPoints).ToList();

        bool ok = WorkerPoolTuner.TryComputeThresholds(history, minWorkers: 1, maxWorkers: 8, out int high, out int low);

        Assert.True(ok);
        Assert.Equal(2, high);
        Assert.Equal(2, low);
    }

    /// <summary>
    /// 样本不足 10 个时不改阈值.
    /// </summary>
    [Fact]
    public void TryComputeThresholds_TooFewSamples_ReturnsFalse()
    {
        var history = Enumerable.Repeat(10, WorkerPoolTuner.MinHistoryPoints - 1).ToList();

        bool ok = WorkerPoolTuner.TryComputeThresholds(history, 1, 8, out int high, out int low);

        Assert.False(ok);
        Assert.Equal(0, high);
        Assert.Equal(0, low);
    }

    /// <summary>
    /// 稳态队列（全是 100）下阈值贴合平均值，但高阈值受 maxWorkers*10 封顶.
    /// </summary>
    /// <remarks>
    /// 上限 8 个线程 → 高阈值封顶 80，所以 100 的稳态会落到 80；
    /// 此时低阈值被抬到 100 会越过上限，实现里会把它压回高阈值，保证 low ≤ high。
    /// </remarks>
    [Fact]
    public void TryComputeThresholds_SteadyHistory_ConvergesAroundAverage()
    {
        var history = Enumerable.Repeat(100, 20).ToList();

        bool ok = WorkerPoolTuner.TryComputeThresholds(history, 1, 8, out int high, out int low);

        Assert.True(ok);
        Assert.Equal(80, high);
        Assert.Equal(80, low);
    }

    /// <summary>
    /// 波动历史下低阈值必须严格小于高阈值，且都落在 [1, maxWorkers*10] 区间.
    /// </summary>
    [Fact]
    public void TryComputeThresholds_VolatileHistory_KeepsLowBelowHigh()
    {
        var history = new List<int> { 0, 200, 0, 200, 0, 200, 0, 200, 0, 200, 0, 200 };

        bool ok = WorkerPoolTuner.TryComputeThresholds(history, minWorkers: 2, maxWorkers: 8, out int high, out int low);

        Assert.True(ok);
        Assert.True(low <= high, $"低阈值 {low} 不应大于高阈值 {high}");
        Assert.InRange(low, 1, 80);
        Assert.InRange(high, 1, 80);
        Assert.True(high >= 4, "高阈值不该低于 minWorkers*2");
    }

    /// <summary>
    /// 空历史/null 不抛异常，只是返回 false.
    /// </summary>
    [Fact]
    public void TryComputeThresholds_NullHistory_ReturnsFalse()
    {
        Assert.False(WorkerPoolTuner.TryComputeThresholds(null!, 1, 8, out _, out _));
    }
}
