// <copyright file="StorageStartupStateTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// <see cref="StorageStartupState"/>：把"还在初始化"与"初始化失败"分成两种可读状态.
/// </summary>
/// <remarks>
/// <para>这套状态存在的唯一理由是让探活能区分两件事：MySQL 建表要 1~2 分钟（该等），
/// 连接串写错（该看日志）。如果两者都表现成"连不上"或都表现成 503，编排层只能二选一地误判。</para>
/// <para>因此这里锁三条：未开始时不能自称 ready；失败是终态、不能被迟到的成功覆盖；
/// 重复 MarkStarted 不重置计时器（否则"卡了 90 秒"会显示成"刚开始"）。</para>
/// </remarks>
public sealed class StorageStartupStateTests
{
    /// <summary>
    /// 刚构造时是 Pending，且不能自称就绪.
    /// </summary>
    [Fact]
    public void NewState_IsPendingAndNotReady()
    {
        var snapshot = new StorageStartupState().Snapshot();

        Assert.Equal(StorageStartupPhase.Pending, snapshot.Phase);
        Assert.True(snapshot.Starting);
        Assert.False(snapshot.Ready);
        Assert.Equal("starting", snapshot.Status);
        Assert.Null(snapshot.Error);
    }

    /// <summary>
    /// 开始初始化后进入 Initializing，并记下存储实现名.
    /// </summary>
    [Fact]
    public void MarkStarted_RecordsStorageName()
    {
        var state = new StorageStartupState();

        state.MarkStarted("MySQLStorage");

        var snapshot = state.Snapshot();
        Assert.Equal(StorageStartupPhase.Initializing, snapshot.Phase);
        Assert.Equal("MySQLStorage", snapshot.StorageName);
        Assert.False(snapshot.Ready);
    }

    /// <summary>
    /// 成功后进入 Ready，错误被清空.
    /// </summary>
    [Fact]
    public void MarkReady_SetsReadyAndClearsError()
    {
        var state = new StorageStartupState();
        state.MarkStarted("SQLiteStorage");

        state.MarkReady();

        var snapshot = state.Snapshot();
        Assert.Equal(StorageStartupPhase.Ready, snapshot.Phase);
        Assert.True(snapshot.Ready);
        Assert.False(snapshot.Starting);
        Assert.Equal("ready", snapshot.Status);
        Assert.Null(snapshot.Error);
    }

    /// <summary>
    /// 失败后带回原因，且不能自称就绪.
    /// </summary>
    [Fact]
    public void MarkFailed_CarriesMessage()
    {
        var state = new StorageStartupState();
        state.MarkStarted("MySQLStorage");

        state.MarkFailed(new InvalidOperationException("Access denied for user 'root'"));

        var snapshot = state.Snapshot();
        Assert.Equal(StorageStartupPhase.Failed, snapshot.Phase);
        Assert.False(snapshot.Ready);
        Assert.False(snapshot.Starting);
        Assert.Equal("unhealthy", snapshot.Status);
        Assert.Contains("Access denied", snapshot.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// 失败是终态：迟到的成功不能把 unhealthy 抹成 ready.
    /// </summary>
    /// <remarks>
    /// 否则会同时存在一条"初始化失败"的错误日志和一个 200 的健康端点，运维不知道该信哪个。
    /// </remarks>
    [Fact]
    public void MarkReady_AfterFailure_DoesNotOverwrite()
    {
        var state = new StorageStartupState();
        state.MarkStarted("MySQLStorage");
        state.MarkFailed(new InvalidOperationException("boom"));

        state.MarkReady();

        var snapshot = state.Snapshot();
        Assert.Equal(StorageStartupPhase.Failed, snapshot.Phase);
        Assert.False(snapshot.Ready);
        Assert.Equal("boom", snapshot.Error);
    }

    /// <summary>
    /// 重复 MarkStarted 不重置开始时间.
    /// </summary>
    /// <remarks>
    /// /start 与宿主启动都会触发一次初始化（幂等），若每次都重置计时，
    /// "卡了 90 秒"会被算成"刚开始 0 秒"，恰好把要排查的现象抹掉。
    /// </remarks>
    [Fact]
    public void MarkStarted_Twice_KeepsOriginalTimer()
    {
        var state = new StorageStartupState();
        state.MarkStarted("MySQLStorage");
        Thread.Sleep(60);
        var first = state.Snapshot().ElapsedSeconds;

        state.MarkStarted("MySQLStorage");
        var second = state.Snapshot().ElapsedSeconds;

        Assert.True(second >= first, $"重复 MarkStarted 后耗时应继续增长：first={first}, second={second}");
    }

    /// <summary>
    /// 快照是值拷贝：取完之后状态继续变化，不影响已取到的快照.
    /// </summary>
    [Fact]
    public void Snapshot_IsImmutableCopy()
    {
        var state = new StorageStartupState();
        state.MarkStarted("FileStorage");

        var before = state.Snapshot();
        var elapsedBefore = before.ElapsedSeconds;
        state.MarkReady();

        Assert.Equal(StorageStartupPhase.Initializing, before.Phase);
        Assert.Equal(elapsedBefore, before.ElapsedSeconds);
        Assert.Equal(StorageStartupPhase.Ready, state.Snapshot().Phase);
    }
}
