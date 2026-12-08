// <copyright file="BlobGcAllowanceGateTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 内容块回收“空引用集放行”窗口的测试.
/// </summary>
public class BlobGcAllowanceGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 14, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// 什么都没配：不放行，且不算“有意图”（不该刷警告）.
    /// </summary>
    [Fact]
    public void Evaluate_NothingConfigured_NotPermittedAndNoIntent()
    {
        var state = BlobGcAllowanceGate.EvaluateConfig(new BlobGcConfig(), Now);

        Assert.False(state.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonNone, state.Reason);
        Assert.False(state.HasIntent);
        Assert.Null(state.Until);
    }

    /// <summary>
    /// 旧写法（只给开关不给时间戳）不再放行——这是本次行为变更的核心.
    /// </summary>
    [Fact]
    public void Evaluate_SwitchOnly_IsRejected()
    {
        var state = BlobGcAllowanceGate.EvaluateConfig(
            new BlobGcConfig { AllowEmptyReferenceSet = true },
            Now);

        Assert.False(state.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonUntilMissing, state.Reason);
        Assert.True(state.HasIntent);
    }

    /// <summary>
    /// 时间戳在未来且开关打开：放行.
    /// </summary>
    [Fact]
    public void Evaluate_FutureUntil_IsPermitted()
    {
        var until = Now.AddHours(2);

        var state = BlobGcAllowanceGate.EvaluateConfig(
            new BlobGcConfig { AllowEmptyReferenceSet = true, AllowUntil = until.ToString("o") },
            Now);

        Assert.True(state.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonWindowActive, state.Reason);
        Assert.Equal(until, state.Until);
    }

    /// <summary>
    /// 时间戳在过去：过期即失效，不看“有没有被用过”.
    /// </summary>
    [Fact]
    public void Evaluate_PastUntil_IsExpired()
    {
        var state = BlobGcAllowanceGate.EvaluateConfig(
            new BlobGcConfig { AllowEmptyReferenceSet = true, AllowUntil = Now.AddMinutes(-1).ToString("o") },
            Now);

        Assert.False(state.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonWindowExpired, state.Reason);
    }

    /// <summary>
    /// 边界：当前时间正好等于截止时间，按过期处理（严格小于才放行）.
    /// </summary>
    [Fact]
    public void Evaluate_ExactDeadline_IsExpired()
    {
        var state = BlobGcAllowanceGate.EvaluateConfig(
            new BlobGcConfig { AllowEmptyReferenceSet = true, AllowUntil = Now.ToString("o") },
            Now);

        Assert.False(state.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonWindowExpired, state.Reason);
    }

    /// <summary>
    /// 时间戳写坏：按不放行处理，不能因为“解析失败”而落到“不限”.
    /// </summary>
    [Fact]
    public void Evaluate_InvalidUntil_FailsClosed()
    {
        var state = BlobGcAllowanceGate.EvaluateConfig(
            new BlobGcConfig { AllowEmptyReferenceSet = true, AllowUntil = "明天早上" },
            Now);

        Assert.False(state.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonUntilInvalid, state.Reason);
        Assert.Null(state.Until);
    }

    /// <summary>
    /// 只给时间戳不给开关：不放行，理由要能区分“被忽略”.
    /// </summary>
    [Fact]
    public void Evaluate_UntilWithoutSwitch_IsRejected()
    {
        var state = BlobGcAllowanceGate.EvaluateConfig(
            new BlobGcConfig { AllowUntil = Now.AddHours(1).ToString("o") },
            Now);

        Assert.False(state.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonSwitchOff, state.Reason);
        Assert.NotNull(state.Until);
    }

    /// <summary>
    /// 同一个窗口只放行一次：第二次评估返回 already-used.
    /// </summary>
    [Fact]
    public void Evaluate_SameWindowTwice_SecondIsAlreadyUsed()
    {
        var gate = new BlobGcAllowanceGate();
        var config = new BlobGcConfig
        {
            AllowEmptyReferenceSet = true,
            AllowUntil = Now.AddHours(1).ToString("o"),
        };

        var first = gate.Evaluate(config, Now);
        Assert.True(first.Permitted);

        var second = gate.Evaluate(config, Now);
        Assert.True(second.Permitted); // 还没 MarkConsumed，窗口本身仍有效

        gate.MarkConsumed(first);

        var third = gate.Evaluate(config, Now);
        Assert.False(third.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonAlreadyUsed, third.Reason);
    }

    /// <summary>
    /// 换一个新的截止时间等于新开一个窗口，不该被上一个窗口的“已用过”拦住.
    /// </summary>
    [Fact]
    public void Evaluate_NewWindowAfterConsumed_IsPermittedAgain()
    {
        var gate = new BlobGcAllowanceGate();
        var firstConfig = new BlobGcConfig
        {
            AllowEmptyReferenceSet = true,
            AllowUntil = Now.AddHours(1).ToString("o"),
        };

        var first = gate.Evaluate(firstConfig, Now);
        gate.MarkConsumed(first);

        var secondConfig = new BlobGcConfig
        {
            AllowEmptyReferenceSet = true,
            AllowUntil = Now.AddHours(3).ToString("o"),
        };

        var second = gate.Evaluate(secondConfig, Now);
        Assert.True(second.Permitted);
        Assert.Equal(BlobGcAllowanceGate.ReasonWindowActive, second.Reason);
    }
}