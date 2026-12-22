// <copyright file="MaintenanceStatusRegistryTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using CrawlerFramework.CrawlerCore.Maintenance;
using Xunit;

/// <summary>
/// 维护任务状态登记表的测试.
/// </summary>
public class MaintenanceStatusRegistryTests
{
    /// <summary>
    /// 没登记过的任务：返回空状态而不是 null，任务名带上（避免调用方拿到无名对象）.
    /// </summary>
    [Fact]
    public void Get_UnknownTask_ReturnsEmptyStatusWithTaskName()
    {
        var registry = new MaintenanceStatusRegistry();

        var status = registry.Get(MaintenanceStatusRegistry.BlobGc);

        Assert.Equal(MaintenanceStatusRegistry.BlobGc, status.Task);
        Assert.Null(status.LastRunAt);
        Assert.Null(status.Outcome);
        Assert.False(status.Enabled);
    }

    /// <summary>
    /// 后端不支持：要能和"配置里关了"区分开，且不残留上一次的运行信息.
    /// </summary>
    [Fact]
    public void Configure_Unsupported_MarksUnsupportedAndClearsRunInfo()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.RawDataCleanup, enabled: true);
        registry.MarkCompleted(
            MaintenanceStatusRegistry.RawDataCleanup,
            new Dictionary<string, long> { ["cleared"] = 5 },
            DateTimeOffset.UtcNow.AddHours(1));

        registry.Configure(
            MaintenanceStatusRegistry.RawDataCleanup,
            enabled: false,
            unsupported: "MongoDBStorage");

        var status = registry.Get(MaintenanceStatusRegistry.RawDataCleanup);
        Assert.Equal(MaintenanceOutcomes.Unsupported, status.Outcome);
        Assert.Equal("MongoDBStorage", status.Unsupported);
        Assert.False(status.Enabled);
        Assert.Null(status.LastRunAt);
        Assert.Null(status.Counters);
        Assert.Null(status.NextRunAt);
    }

    /// <summary>
    /// 运行中关掉：保留上次结果（历史事实），但把"下次运行"清掉（已不会有下次）.
    /// </summary>
    [Fact]
    public void Configure_DisabledAfterRun_KeepsLastRunButClearsNextRun()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.BlobGc, enabled: true);
        var nextRun = DateTimeOffset.UtcNow.AddHours(24);
        registry.MarkCompleted(MaintenanceStatusRegistry.BlobGc, null, nextRun);

        registry.Configure(MaintenanceStatusRegistry.BlobGc, enabled: false);

        var status = registry.Get(MaintenanceStatusRegistry.BlobGc);
        Assert.Equal(MaintenanceOutcomes.Disabled, status.Outcome);
        Assert.NotNull(status.LastRunAt);
        Assert.Null(status.NextRunAt);
    }

    /// <summary>
    /// 跳过：结果码是 skipped、原因照写，且 Enabled 仍为 true——"没跑"不等于"没开".
    /// </summary>
    [Fact]
    public void MarkSkipped_RecordsReasonAndKeepsEnabled()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.ApiIndexRetention, enabled: true);
        var nextRun = DateTimeOffset.UtcNow.AddHours(24);

        registry.MarkSkipped(MaintenanceStatusRegistry.ApiIndexRetention, "crawlerBusy", nextRun);

        var status = registry.Get(MaintenanceStatusRegistry.ApiIndexRetention);
        Assert.True(status.Enabled);
        Assert.Equal(MaintenanceOutcomes.Skipped, status.Outcome);
        Assert.Equal("crawlerBusy", status.SkipReason);
        Assert.Null(status.Error);
        Assert.Equal(nextRun, status.NextRunAt);
        Assert.NotNull(status.LastRunAt);
    }

    /// <summary>
    /// 完成：计数与下次时间都要带出来（/status 上"还欠多少"就靠 counters.remaining）.
    /// </summary>
    [Fact]
    public void MarkCompleted_StoresCountersAndNextRun()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.RawDataCleanup, enabled: true);
        var counters = new Dictionary<string, long>
        {
            ["eligible"] = 12,
            ["cleared"] = 5,
            ["remaining"] = 7,
        };
        var nextRun = DateTimeOffset.UtcNow.AddHours(24);

        registry.MarkCompleted(MaintenanceStatusRegistry.RawDataCleanup, counters, nextRun);

        var status = registry.Get(MaintenanceStatusRegistry.RawDataCleanup);
        Assert.Equal(MaintenanceOutcomes.Ok, status.Outcome);
        Assert.NotNull(status.Counters);
        Assert.Equal(7, status.Counters!["remaining"]);
        Assert.Equal(nextRun, status.NextRunAt);
        Assert.Null(status.SkipReason);
    }

    /// <summary>
    /// 失败与被拦截是两种事：前者等下一轮，后者要人判断，不能混成一个字段值.
    /// </summary>
    [Fact]
    public void MarkFailedAndBlocked_ProduceDistinctOutcomes()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.BlobGc, enabled: true);
        var nextRun = DateTimeOffset.UtcNow.AddHours(24);

        registry.MarkFailed(MaintenanceStatusRegistry.BlobGc, "disk full", nextRun);
        var failed = registry.Get(MaintenanceStatusRegistry.BlobGc);

        registry.MarkBlocked(MaintenanceStatusRegistry.BlobGc, "引用集有 2 条读不出来", nextRun);
        var blocked = registry.Get(MaintenanceStatusRegistry.BlobGc);

        Assert.Equal(MaintenanceOutcomes.Failed, failed.Outcome);
        Assert.Equal("disk full", failed.Error);
        Assert.Equal(MaintenanceOutcomes.Blocked, blocked.Outcome);
        Assert.Equal("引用集有 2 条读不出来", blocked.Error);
        Assert.NotEqual(failed.Outcome, blocked.Outcome);
    }

    /// <summary>
    /// 快照是复制：拿出去之后登记表继续被写，读到的那份不变；反之亦然.
    /// </summary>
    [Fact]
    public void Snapshot_IsIsolatedFromLaterWrites()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.RawDataCleanup, enabled: true);
        registry.MarkCompleted(
            MaintenanceStatusRegistry.RawDataCleanup,
            new Dictionary<string, long> { ["cleared"] = 1 },
            DateTimeOffset.UtcNow.AddHours(1));

        var snapshot = registry.Snapshot();
        registry.MarkCompleted(
            MaintenanceStatusRegistry.RawDataCleanup,
            new Dictionary<string, long> { ["cleared"] = 2 },
            DateTimeOffset.UtcNow.AddHours(2));

        Assert.Equal(1, snapshot[MaintenanceStatusRegistry.RawDataCleanup].Counters!["cleared"]);
        Assert.Equal(2, registry.Get(MaintenanceStatusRegistry.RawDataCleanup).Counters!["cleared"]);
        Assert.Single(snapshot);
    }

    /// <summary>
    /// 多个任务各自独立的键：写一个不影响另一个，快照里按写入出现.
    /// </summary>
    [Fact]
    public void MultipleTasks_AreIndependentAndAllVisible()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.RawDataCleanup, enabled: true);
        registry.Configure(MaintenanceStatusRegistry.BlobGc, enabled: false);
        registry.Configure(MaintenanceStatusRegistry.ApiIndexRetention, enabled: true);

        registry.MarkCompleted(
            MaintenanceStatusRegistry.RawDataCleanup,
            null,
            DateTimeOffset.UtcNow.AddHours(1));

        var snapshot = registry.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal(MaintenanceOutcomes.Ok, snapshot[MaintenanceStatusRegistry.RawDataCleanup].Outcome);
        Assert.Equal(MaintenanceOutcomes.Disabled, snapshot[MaintenanceStatusRegistry.BlobGc].Outcome);
        Assert.Equal(
            new[] { MaintenanceStatusRegistry.RawDataCleanup, MaintenanceStatusRegistry.BlobGc, MaintenanceStatusRegistry.ApiIndexRetention }
                .OrderBy(x => x, StringComparer.Ordinal),
            snapshot.Keys.OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>
    /// 关闭时把"什么不生效"写进状态：光有 enabled=false 看不出上限其实不管事.
    /// </summary>
    [Fact]
    public void Configure_DisabledWithNote_ExposesWhyNothingHappens()
    {
        var registry = new MaintenanceStatusRegistry();

        registry.Configure(
            MaintenanceStatusRegistry.ApiIndexRetention,
            enabled: false,
            note: "enabled=false：MaxEntries 与 RetentionDays 都不会生效");

        var status = registry.Get(MaintenanceStatusRegistry.ApiIndexRetention);
        Assert.False(status.Enabled);
        Assert.Equal(MaintenanceOutcomes.Disabled, status.Outcome);
        Assert.Contains("MaxEntries", status.Note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 开着但 dryRun 的提醒同样挂在状态上，且一轮跑完（MarkCompleted）不会把提醒冲掉.
    /// </summary>
    [Fact]
    public void Note_SurvivesCompletedRun()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(
            MaintenanceStatusRegistry.ApiIndexRetention,
            enabled: true,
            note: "dryRun=true：只统计不删除");

        registry.MarkCompleted(
            MaintenanceStatusRegistry.ApiIndexRetention,
            new Dictionary<string, long> { ["cleared"] = 120 },
            DateTimeOffset.UtcNow.AddHours(24));

        var status = registry.Get(MaintenanceStatusRegistry.ApiIndexRetention);
        Assert.Equal(MaintenanceOutcomes.Ok, status.Outcome);
        Assert.Equal(120, status.Counters!["cleared"]);
        Assert.Contains("dryRun", status.Note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 重新 Configure 时 note 跟着换：从"没启用"改成"启用且真删"就没有提醒了.
    /// </summary>
    [Fact]
    public void Reconfigure_ReplacesNote()
    {
        var registry = new MaintenanceStatusRegistry();
        registry.Configure(MaintenanceStatusRegistry.ApiIndexRetention, enabled: false, note: "旧提醒");

        registry.Configure(MaintenanceStatusRegistry.ApiIndexRetention, enabled: true, note: null);

        var status = registry.Get(MaintenanceStatusRegistry.ApiIndexRetention);
        Assert.True(status.Enabled);
        Assert.Null(status.Note);
    }
}
