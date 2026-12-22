// <copyright file="RetentionNotesTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using CrawlerFramework.CrawlerCore.Maintenance;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// <see cref="RetentionNotes"/>：把"这次配置不会发生什么"说清楚.
/// </summary>
/// <remarks>
/// <para>背景：默认值是 <c>Enabled=false</c> + <c>DryRun=true</c>，但同一份配置里明明白白写着
/// <c>MaxEntries=100000</c> / <c>RetentionDays=30</c>，读配置的人很容易以为"已经在管了"。</para>
/// <para>三种组合都要有确定答案：关着 → 上限不生效；开着但 dryRun → 只统计不删；开着且真删 → 没什么可提醒的。</para>
/// </remarks>
public sealed class RetentionNotesTests
{
    /// <summary>
    /// 没启用：两个上限都不生效，且要说清各是多少.
    /// </summary>
    [Fact]
    public void Disabled_SaysLimitsDoNotApply()
    {
        var note = RetentionNotes.Describe(new ApiIndexRetentionConfig { Enabled = false, MaxEntries = 100000, RetentionDays = 30 });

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
        var note = RetentionNotes.Describe(new ApiIndexRetentionConfig { Enabled = true, DryRun = true });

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
        Assert.Null(RetentionNotes.Describe(new ApiIndexRetentionConfig { Enabled = true, DryRun = false }));
    }
}
