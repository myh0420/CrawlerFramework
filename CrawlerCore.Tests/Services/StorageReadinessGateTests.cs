// <copyright file="StorageReadinessGateTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// <see cref="StorageReadinessGate"/>：只有"没注册状态"或"Ready"才放行，其余一律快答 503.
/// </summary>
/// <remarks>
/// 这条判定决定读端点在建表期间是"5ms 答 503"还是"排队 13.78s"，
/// 也决定失败态会不会被当成"再等等就好了"。
/// </remarks>
public sealed class StorageReadinessGateTests
{
    /// <summary>
    /// 未注册初始化状态（Console / 单测 / 不完全装配）视为已就绪，保持旧行为.
    /// </summary>
    [Fact]
    public void NullState_Allows()
    {
        var decision = StorageReadinessGate.Evaluate(null);

        Assert.True(decision.Allow);
        Assert.Equal(0, decision.RetryAfterSeconds);
        Assert.Equal("NotTracked", decision.State);
        Assert.Null(decision.Message);
    }

    /// <summary>
    /// 刚起来还没开始初始化：也要快答，不能因为"还没开始"就放行去撞锁.
    /// </summary>
    [Fact]
    public void Pending_DeniesWithShortRetry()
    {
        var state = new StorageStartupState();

        var decision = StorageReadinessGate.Evaluate(state);

        Assert.False(decision.Allow);
        Assert.Equal(StorageReadinessGate.StartingRetryAfterSeconds, decision.RetryAfterSeconds);
        Assert.Equal("Pending", decision.State);
        Assert.Contains("尚未开始", decision.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 初始化中：带已耗时，方便一眼看出"卡了多久".
    /// </summary>
    [Fact]
    public void Initializing_DeniesAndReportsElapsed()
    {
        var state = new StorageStartupState();
        state.MarkStarted("MySQLStorage");

        var decision = StorageReadinessGate.Evaluate(state);

        Assert.False(decision.Allow);
        Assert.Equal("Initializing", decision.State);
        Assert.NotNull(decision.InitSeconds);
        Assert.Contains("初始化中", decision.Message, StringComparison.Ordinal);
        Assert.Contains("5 秒后重试", decision.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 就绪后放行，且不再带说明.
    /// </summary>
    [Fact]
    public void Ready_Allows()
    {
        var state = new StorageStartupState();
        state.MarkStarted("MySQLStorage");
        state.MarkReady();

        var decision = StorageReadinessGate.Evaluate(state);

        Assert.True(decision.Allow);
        Assert.Equal(0, decision.RetryAfterSeconds);
        Assert.Equal("Ready", decision.State);
        Assert.Null(decision.Message);
    }

    /// <summary>
    /// 失败是终态：重试间隔要明显拉长，并说清"重启前重试没用".
    /// </summary>
    [Fact]
    public void Failed_DeniesWithLongRetryAndReason()
    {
        var state = new StorageStartupState();
        state.MarkStarted("MySQLStorage");
        state.MarkFailed(new InvalidOperationException("Unable to connect to any of the specified MySQL hosts."));

        var decision = StorageReadinessGate.Evaluate(state);

        Assert.False(decision.Allow);
        Assert.Equal(StorageReadinessGate.UnhealthyRetryAfterSeconds, decision.RetryAfterSeconds);
        Assert.Equal("Failed", decision.State);
        Assert.Contains("Unable to connect", decision.Message, StringComparison.Ordinal);
        Assert.Contains("/health", decision.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 迟到的成功不能把失败态翻回来：判定必须和 <c>/health</c> 说同一件事.
    /// </summary>
    [Fact]
    public void Failed_StaysDeniedAfterLateReady()
    {
        var state = new StorageStartupState();
        state.MarkStarted("MySQLStorage");
        state.MarkFailed(new InvalidOperationException("boom"));
        state.MarkReady();

        var decision = StorageReadinessGate.Evaluate(state);

        Assert.False(decision.Allow);
        Assert.Equal("Failed", decision.State);
    }

    /// <summary>
    /// 两个重试间隔必须是正数，且失败态明显长于初始化态（否则等于朝死端点连刷）.
    /// </summary>
    [Fact]
    public void RetryIntervals_ArePositiveAndOrdered()
    {
        Assert.True(StorageReadinessGate.StartingRetryAfterSeconds > 0);
        Assert.True(StorageReadinessGate.UnhealthyRetryAfterSeconds > StorageReadinessGate.StartingRetryAfterSeconds);
    }
}
