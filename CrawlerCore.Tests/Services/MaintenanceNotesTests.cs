// <copyright file="MaintenanceNotesTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using CrawlerFramework.CrawlerCore.Maintenance;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// <see cref="MaintenanceNotes"/>：把"这次配置不会发生什么"说清楚.
/// </summary>
/// <remarks>
/// <para>背景：默认值是 <c>Enabled=false</c> + <c>DryRun=true</c>，但同一份配置里明明白白写着
/// <c>MaxEntries=100000</c> / <c>RetentionDays=30</c>，读配置的人很容易以为"已经在管了"。</para>
/// <para>三种组合都要有确定答案：关着 → 上限不生效；开着但 dryRun → 只统计不删；开着且真删 → 没什么可提醒的。</para>
/// </remarks>
public sealed class MaintenanceNotesTests
{
    /// <summary>
    /// 没启用：两个上限都不生效，且要说清各是多少.
    /// </summary>
    [Fact]
    public void Disabled_SaysLimitsDoNotApply()
    {
        var note = MaintenanceNotes.Describe(new ApiIndexRetentionConfig { Enabled = false, MaxEntries = 100000, RetentionDays = 30 });

        Assert.NotNull(note);
        Assert.Contains("enabled=false", note!, StringComparison.Ordinal);
        Assert.Contains("MaxEntries=100000", note!, StringComparison.Ordinal);
        Assert.Contains("RetentionDays=30", note!, StringComparison.Ordinal);
        Assert.Contains("不会生效", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 开着但 dryRun：会跑会报数，但一条不删.
    /// </summary>
    [Fact]
    public void DryRun_SaysNothingIsDeleted()
    {
        var note = MaintenanceNotes.Describe(new ApiIndexRetentionConfig { Enabled = true, DryRun = true });

        Assert.NotNull(note);
        Assert.Contains("dryRun=true", note!, StringComparison.Ordinal);
        Assert.Contains("只统计不删除", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 开着且真删：没有需要提醒的事，返回 null（不让 /status 塞一条常驻空话）.
    /// </summary>
    [Fact]
    public void EnabledAndReal_SaysNothing()
    {
        Assert.Null(MaintenanceNotes.Describe(new ApiIndexRetentionConfig { Enabled = true, DryRun = false }));
    }

    /// <summary>
    /// RawData 清理没启用：保留天数与单轮上限都不生效，原始字节不会被回收.
    /// </summary>
    [Fact]
    public void RawDataDisabled_SaysLimitsDoNotApply()
    {
        var note = MaintenanceNotes.Describe(new RawDataCleanupConfig { Enabled = false, RetentionDays = 30, MaxRecords = 5000 });

        Assert.NotNull(note);
        Assert.Contains("enabled=false", note!, StringComparison.Ordinal);
        Assert.Contains("RetentionDays=30", note!, StringComparison.Ordinal);
        Assert.Contains("MaxRecords=5000", note!, StringComparison.Ordinal);
        Assert.Contains("原始字节", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// RawData 清理开着但 dryRun：会报 selected，但一个字节都不清.
    /// </summary>
    [Fact]
    public void RawDataDryRun_SaysNothingIsCleaned()
    {
        var note = MaintenanceNotes.Describe(new RawDataCleanupConfig { Enabled = true, DryRun = true });

        Assert.NotNull(note);
        Assert.Contains("dryRun=true", note!, StringComparison.Ordinal);
        Assert.Contains("不会清掉", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 内容块回收没启用：孤儿块不会被回收.
    /// </summary>
    [Fact]
    public void BlobGcDisabled_SaysNothingIsCollected()
    {
        var note = MaintenanceNotes.Describe(new BlobGcConfig { Enabled = false }, DateTimeOffset.UtcNow);

        Assert.NotNull(note);
        Assert.Contains("enabled=false", note!, StringComparison.Ordinal);
        Assert.Contains("只增不减", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 内容块回收开着但 dryRun：报的是候选数，不删文件.
    /// </summary>
    [Fact]
    public void BlobGcDryRun_SaysNoFileIsDeleted()
    {
        var note = MaintenanceNotes.Describe(new BlobGcConfig { Enabled = true, DryRun = true }, DateTimeOffset.UtcNow);

        Assert.NotNull(note);
        Assert.Contains("dryRun=true", note!, StringComparison.Ordinal);
        Assert.Contains("不会删除任何文件", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 放行开关开了但没给时间戳：这属于"看着开了其实没开"，必须点出来.
    /// </summary>
    [Fact]
    public void BlobGcAllowanceWithoutUntil_SaysStillBlocked()
    {
        var note = MaintenanceNotes.Describe(
            new BlobGcConfig { Enabled = true, DryRun = false, AllowEmptyReferenceSet = true },
            DateTimeOffset.Parse("2026-12-22T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));

        Assert.NotNull(note);
        Assert.Contains("allowEmptyReferenceSet=true", note!, StringComparison.Ordinal);
        Assert.Contains("没给 allowUntil", note!, StringComparison.Ordinal);
        Assert.Contains("仍会被拦截", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 时间窗已过：过期不顺延，空引用集这一路仍然被拦.
    /// </summary>
    [Fact]
    public void BlobGcExpiredWindow_SaysStillBlocked()
    {
        var note = MaintenanceNotes.Describe(
            new BlobGcConfig
            {
                Enabled = true,
                DryRun = false,
                AllowEmptyReferenceSet = true,
                AllowUntil = "2026-12-01T00:00:00Z",
            },
            DateTimeOffset.Parse("2026-12-22T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));

        Assert.NotNull(note);
        Assert.Contains("已过期", note!, StringComparison.Ordinal);
        Assert.Contains("不顺延", note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// 启用、真删、且放行意图有效（或压根没有）：没有任何要提醒的，返回 null.
    /// </summary>
    [Fact]
    public void BlobGcHealthy_SaysNothing()
    {
        var now = DateTimeOffset.Parse("2026-12-22T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        Assert.Null(MaintenanceNotes.Describe(new BlobGcConfig { Enabled = true, DryRun = false }, now));
        Assert.Null(
            MaintenanceNotes.Describe(
                new BlobGcConfig
                {
                    Enabled = true,
                    DryRun = false,
                    AllowEmptyReferenceSet = true,
                    AllowUntil = "2026-12-31T00:00:00Z",
                },
                now));
    }
}
