// <copyright file="SelectorHitDiagnosticsTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Diagnostics;

using CrawlerFramework.CrawlerEntity.Diagnostics;
using Xunit;

/// <summary>
/// 选择器命中率统计：分母对不对、排序是不是"最该看的排前面"、上限满了会不会撑爆、空样本会不会吐 NaN。
/// </summary>
public sealed class SelectorHitDiagnosticsTests
{
    /// <summary>
    /// 同一（域名 + 规则）多次记录必须累加，命中率按总尝试次数做分母。
    /// </summary>
    [Fact]
    public void Record_SameRule_AggregatesAndComputesRates()
    {
        var diagnostics = new SelectorHitDiagnostics();

        diagnostics.Record("Example.COM", "title", SelectorHitKind.Exact, "https://example.com/a");
        diagnostics.Record("example.com", "title", SelectorHitKind.Exact, "https://example.com/b");
        diagnostics.Record("example.com", "title", SelectorHitKind.Adaptive, "https://example.com/c");
        diagnostics.Record("example.com", "title", SelectorHitKind.Miss, "https://example.com/d");

        var snapshot = diagnostics.Snapshot();

        var rule = Assert.Single(snapshot.Rules);
        Assert.Equal("example.com", rule.Host);
        Assert.Equal(4, rule.Attempts);
        Assert.Equal(2, rule.Exact);
        Assert.Equal(1, rule.Adaptive);
        Assert.Equal(1, rule.Misses);
        Assert.Equal(0.75d, rule.HitRate);
        Assert.Equal(0.25d, rule.AdaptiveRescueRate);
        Assert.Equal("https://example.com/d", rule.LastUrl);
        Assert.Equal(1, snapshot.RuleCount);
        Assert.Equal(1, snapshot.RuleHostCount);
    }

    /// <summary>
    /// 排序必须是"尝试次数多的在前，其次未命中多的在前"，否则 top=20 会把最该改的规则挤掉。
    /// </summary>
    [Fact]
    public void Snapshot_OrdersByAttemptsThenMisses()
    {
        var diagnostics = new SelectorHitDiagnostics();

        diagnostics.Record("a.com", "rare", SelectorHitKind.Exact);
        for (var i = 0; i < 3; i++)
        {
            diagnostics.Record("b.com", "healthy", SelectorHitKind.Exact);
            diagnostics.Record("c.com", "broken", SelectorHitKind.Miss);
        }

        var rules = diagnostics.Snapshot(20).Rules;

        Assert.Equal(3, rules.Count);
        Assert.Equal("broken", rules[0].Rule);
        Assert.Equal("healthy", rules[1].Rule);
        Assert.Equal("rare", rules[2].Rule);
    }

    /// <summary>
    /// 没有样本时比率必须给 0：NaN 会让前端图表整块空白。
    /// </summary>
    [Fact]
    public void Snapshot_NoSamples_RatesAreZeroNotNaN()
    {
        var snapshot = new SelectorHitDiagnostics().Snapshot();

        Assert.Equal(0, snapshot.Attempts);
        Assert.Equal(0d, snapshot.HitRate);
        Assert.Equal(0d, snapshot.ExactRate);
        Assert.Equal(0d, snapshot.AdaptiveRescueRate);
        Assert.Empty(snapshot.Rules);
        Assert.Equal(0, snapshot.RuleHostCount);
    }

    /// <summary>
    /// 规则名为空是调用方的编程错误，必须拒绝，不能造出一条看不出是谁的脏统计。
    /// </summary>
    [Fact]
    public void Record_EmptyRule_IsRejected()
    {
        var diagnostics = new SelectorHitDiagnostics();

        Assert.False(diagnostics.Record("a.com", "   ", SelectorHitKind.Exact));
        Assert.Equal(0, diagnostics.Snapshot().Attempts);
    }

    /// <summary>
    /// 域名缺失（字典里没有 Url 时）也要归到一个明确的桶，不能静默丢样本。
    /// </summary>
    [Fact]
    public void Record_NullHost_FallsIntoUnknownBucket()
    {
        var diagnostics = new SelectorHitDiagnostics();

        diagnostics.Record(null, "title", SelectorHitKind.Miss);
        diagnostics.Record(string.Empty, "title", SelectorHitKind.Exact);

        var rule = Assert.Single(diagnostics.Snapshot().Rules);
        Assert.Equal("(unknown)", rule.Host);
        Assert.Equal(2, rule.Attempts);
    }

    /// <summary>
    /// 条目数上限是内存护栏：满了以后新条目被丢弃并计数，但已存在的条目仍要能继续累加。
    /// </summary>
    [Fact]
    public void Record_OverMaxEntries_DropsNewButKeepsExisting()
    {
        var diagnostics = new SelectorHitDiagnostics();

        for (var i = 0; i < SelectorHitDiagnostics.MaxEntries; i++)
        {
            Assert.True(diagnostics.Record("a.com", "rule" + i, SelectorHitKind.Exact));
        }

        Assert.False(diagnostics.Record("a.com", "overflow", SelectorHitKind.Exact));
        Assert.True(diagnostics.Record("a.com", "rule0", SelectorHitKind.Exact));

        var snapshot = diagnostics.Snapshot(top: 1);

        Assert.Equal(SelectorHitDiagnostics.MaxEntries, snapshot.RuleCount);
        Assert.Equal(1, snapshot.DroppedEntries);
        Assert.Equal(2, snapshot.Rules[0].Attempts);
        Assert.Single(snapshot.Rules);
    }

    /// <summary>
    /// 改完 XPath 重新观测时，Reset 必须把计数和丢弃数一起归零。
    /// </summary>
    [Fact]
    public void Reset_ClearsCountersAndDropped()
    {
        var diagnostics = new SelectorHitDiagnostics();
        for (var i = 0; i <= SelectorHitDiagnostics.MaxEntries; i++)
        {
            diagnostics.Record("a.com", "rule" + i, SelectorHitKind.Miss);
        }

        Assert.Equal(1, diagnostics.Snapshot().DroppedEntries);

        diagnostics.Reset();

        var snapshot = diagnostics.Snapshot();
        Assert.Equal(0, snapshot.Attempts);
        Assert.Equal(0, snapshot.RuleCount);
        Assert.Equal(0, snapshot.DroppedEntries);
    }

    /// <summary>
    /// top 传 0 或负数时至少回一条，不能回空数组让调用方以为没数据。
    /// </summary>
    [Fact]
    public void Snapshot_NonPositiveTop_StillReturnsOne()
    {
        var diagnostics = new SelectorHitDiagnostics();
        diagnostics.Record("a.com", "title", SelectorHitKind.Exact);

        Assert.Single(diagnostics.Snapshot(0).Rules);
        Assert.Single(diagnostics.Snapshot(-5).Rules);
    }

    /// <summary>
    /// 连续未命中不到阈值不算改版：偶发的列表页、登录墙不该报警。
    /// </summary>
    [Fact]
    public void Snapshot_BelowThreshold_NoAlert()
    {
        var diagnostics = new SelectorHitDiagnostics();

        for (var i = 0; i < SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses - 1; i++)
        {
            diagnostics.Record("a.com", "price", SelectorHitKind.Miss);
        }

        var snapshot = diagnostics.Snapshot();

        Assert.Equal(0, snapshot.StructureAlertCount);
        Assert.Empty(snapshot.StructureAlerts);
    }

    /// <summary>
    /// 连续未命中达阈值即告警，且消息里要说清是哪个域名、哪条规则、连续几页。
    /// </summary>
    [Fact]
    public void Snapshot_ConsecutiveMisses_TriggersRuleAlert()
    {
        var diagnostics = new SelectorHitDiagnostics();

        for (var i = 0; i < SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses; i++)
        {
            diagnostics.Record("a.com", "price", SelectorHitKind.Miss, "https://a.com/p/" + i);
        }

        var snapshot = diagnostics.Snapshot();
        var alert = Assert.Single(snapshot.StructureAlerts);

        Assert.Equal(1, snapshot.StructureAlertCount);
        Assert.Equal(1, snapshot.StructureAlertHostCount);
        Assert.Equal("rule", alert.Level);
        Assert.Equal("a.com", alert.Host);
        Assert.Equal(SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses, alert.ConsecutiveMisses);
        Assert.Contains("price", alert.Message, StringComparison.Ordinal);
        Assert.Contains("a.com", alert.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 中间命中一次就要把连续计数清零：否则一周里零星几次失败会攒成一条假告警。
    /// </summary>
    [Fact]
    public void Snapshot_HitResetsConsecutiveMisses()
    {
        var diagnostics = new SelectorHitDiagnostics();

        for (var i = 0; i < SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses - 1; i++)
        {
            diagnostics.Record("a.com", "price", SelectorHitKind.Miss);
        }

        diagnostics.Record("a.com", "price", SelectorHitKind.Exact);
        for (var i = 0; i < SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses - 1; i++)
        {
            diagnostics.Record("a.com", "price", SelectorHitKind.Miss);
        }

        var stat = Assert.Single(diagnostics.Snapshot().Rules);

        Assert.Equal(SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses - 1, stat.ConsecutiveMisses);
        Assert.Empty(diagnostics.Snapshot().StructureAlerts);
    }

    /// <summary>
    /// 同一域名多条规则一起哑火要比单条更严重：整站告警排在明细前面，且只算一个域名。
    /// </summary>
    [Fact]
    public void Snapshot_TwoRulesOnSameHost_AddsHostAlert()
    {
        var diagnostics = new SelectorHitDiagnostics();

        foreach (var rule in new[] { "price", "title" })
        {
            for (var i = 0; i < SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses; i++)
            {
                diagnostics.Record("a.com", rule, SelectorHitKind.Miss);
            }
        }

        var snapshot = diagnostics.Snapshot();

        Assert.Equal(3, snapshot.StructureAlertCount);
        Assert.Equal(1, snapshot.StructureAlertHostCount);
        Assert.Equal("host", snapshot.StructureAlerts[0].Level);
        Assert.Equal(2, snapshot.StructureAlerts[0].RuleCount);
    }

    /// <summary>
    /// 解析异常既不算命中也不算未命中：它不清零连续计数，也不累加，避免把配置错当成改版。
    /// </summary>
    [Fact]
    public void Snapshot_ErrorDoesNotResetOrIncrementConsecutiveMisses()
    {
        var diagnostics = new SelectorHitDiagnostics();

        for (var i = 0; i < 3; i++)
        {
            diagnostics.Record("a.com", "price", SelectorHitKind.Miss);
        }

        diagnostics.Record("a.com", "price", SelectorHitKind.Error);

        var stat = Assert.Single(diagnostics.Snapshot().Rules);

        Assert.Equal(3, stat.ConsecutiveMisses);
        Assert.Equal(1, stat.Errors);
    }

    /// <summary>
    /// Reset 之后告警必须跟着消失，否则改完选择器页面还挂着旧警告。
    /// </summary>
    [Fact]
    public void Reset_ClearsAlerts()
    {
        var diagnostics = new SelectorHitDiagnostics();
        for (var i = 0; i < SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses; i++)
        {
            diagnostics.Record("a.com", "price", SelectorHitKind.Miss);
        }

        Assert.NotEmpty(diagnostics.Snapshot().StructureAlerts);

        diagnostics.Reset();

        Assert.Empty(diagnostics.Snapshot().StructureAlerts);
    }
}
