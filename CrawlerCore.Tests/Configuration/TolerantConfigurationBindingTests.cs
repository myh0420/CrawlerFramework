// <copyright file="TolerantConfigurationBindingTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

/// <summary>
/// 配置空值容错绑定的测试.
/// </summary>
/// <remarks>
/// 这批用例锁死的是"显式 null 不该打死宿主"这条：写 <c>"maxEntries": null</c> 的本意是"用默认值"，
/// 而 <c>ConfigurationBinder</c> 拿到空串会抛 <c>InvalidOperationException</c>，宿主启动失败。
/// </remarks>
public class TolerantConfigurationBindingTests
{
    private const string Path = "crawlerConfig:Storage:ApiIndexRetention";

    /// <summary>
    /// 先确认裸绑确实会炸——不然容错层就没有存在理由，也说明不了修的是真问题.
    /// </summary>
    [Fact]
    public void RawBinder_EmptyInt_Throws()
    {
        var configuration = Build((Path + ":MaxEntries", string.Empty));

        var error = Assert.Throws<InvalidOperationException>(
            () => configuration.GetSection(Path).Get<ApiIndexRetentionConfig>());

        Assert.Contains("MaxEntries", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// JSON 里的 null 会被折叠成空串，容错后按默认值（10 万）走，不抛.
    /// </summary>
    [Fact]
    public void EmptyInt_IsTreatedAsNotConfigured()
    {
        var configuration = Build((Path + ":MaxEntries", string.Empty));

        var options = configuration.GetTolerant<ApiIndexRetentionConfig>(Path);

        Assert.NotNull(options);
        Assert.Equal(100_000, options!.MaxEntries);
    }

    /// <summary>
    /// 有些提供程序保留 null 而不是转成空串，同样要放过.
    /// </summary>
    [Fact]
    public void NullInt_IsTreatedAsNotConfigured()
    {
        var configuration = Build((Path + ":MaxEntries", null));

        var options = configuration.GetTolerant<ApiIndexRetentionConfig>(Path);

        Assert.NotNull(options);
        Assert.Equal(100_000, options!.MaxEntries);
    }

    /// <summary>
    /// 只有空白字符也算没写：肉眼看不出来，但一样会让 int 转换失败.
    /// </summary>
    [Fact]
    public void WhitespaceOnly_IsTreatedAsNotConfigured()
    {
        var configuration = Build((Path + ":MaxEntries", "   "));

        var options = configuration.GetTolerant<ApiIndexRetentionConfig>(Path);

        Assert.Equal(100_000, options!.MaxEntries);
    }

    /// <summary>
    /// 空值只影响它自己，同级其它键必须照常生效——不能因为一个手抖把整节丢回默认.
    /// </summary>
    [Fact]
    public void BlankKey_DoesNotResetSiblings()
    {
        var configuration = Build(
            (Path + ":Enabled", "true"),
            (Path + ":RetentionDays", "7"),
            (Path + ":MaxEntries", string.Empty),
            (Path + ":IntervalHours", "3"),
            (Path + ":DryRun", "false"));

        var options = configuration.GetTolerant<ApiIndexRetentionConfig>(Path);

        Assert.NotNull(options);
        Assert.True(options!.Enabled);
        Assert.Equal(7, options.RetentionDays);
        Assert.Equal(100_000, options.MaxEntries);
        Assert.Equal(3, options.IntervalHours);
        Assert.False(options.DryRun);
    }

    /// <summary>
    /// 非空的非法值仍然要抛：那是写错了，早失败好过静默用默认值.
    /// </summary>
    [Fact]
    public void NonEmptyInvalidValue_StillThrows()
    {
        var configuration = Build((Path + ":MaxEntries", "abc"));

        Assert.Throws<InvalidOperationException>(
            () => configuration.GetTolerant<ApiIndexRetentionConfig>(Path));
    }

    /// <summary>
    /// 整节不存在时返回 null，与 <c>Get&lt;T&gt;()</c> 一致，调用方据此判"没开".
    /// </summary>
    [Fact]
    public void MissingSection_ReturnsNull()
    {
        var configuration = Build(("Some:Other:Key", "1"));

        Assert.Null(configuration.GetTolerant<ApiIndexRetentionConfig>(Path));
    }

    /// <summary>
    /// 没有空值时走原生绑定路径，行为与 <c>Get&lt;T&gt;()</c> 完全一致（不是"差不多的另一条路"）.
    /// </summary>
    [Fact]
    public void NoBlankValues_MatchesRawBinding()
    {
        var configuration = Build(
            (Path + ":Enabled", "true"),
            (Path + ":MaxEntries", "12345"),
            (Path + ":DryRun", "false"));

        var tolerant = configuration.GetTolerant<ApiIndexRetentionConfig>(Path);
        var raw = configuration.GetSection(Path).Get<ApiIndexRetentionConfig>();

        Assert.NotNull(tolerant);
        Assert.NotNull(raw);
        Assert.Equal(raw!.Enabled, tolerant!.Enabled);
        Assert.Equal(raw.MaxEntries, tolerant.MaxEntries);
        Assert.Equal(raw.DryRun, tolerant.DryRun);
    }

    /// <summary>
    /// 被当成"没写"的键要点名报出来，否则运维永远不知道配置里有该删的行.
    /// </summary>
    [Fact]
    public void BlankKey_IsReportedToLogger()
    {
        var configuration = Build(
            (Path + ":MaxEntries", string.Empty),
            (Path + ":RetentionDays", string.Empty));
        var logger = new Mock<ILogger>();

        configuration.GetTolerant<ApiIndexRetentionConfig>(Path, logger.Object);

        logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("MaxEntries", StringComparison.Ordinal)
                    && state.ToString()!.Contains("RetentionDays", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    /// <summary>
    /// 层级节点（自身 Value 为 null）不是"空值配置"，不能进警告里凑数.
    /// </summary>
    [Fact]
    public void SectionNodes_AreNotReportedAsBlank()
    {
        var configuration = Build(
            (Path + ":MaxEntries", string.Empty),
            (Path + ":Nested:Depth", "2"));
        var logger = new Mock<ILogger>();

        configuration.GetTolerant<ApiIndexRetentionConfig>(Path, logger.Object);

        logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("MaxEntries", StringComparison.Ordinal)
                    && !state.ToString()!.Contains("Nested", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    /// <summary>
    /// 全空也能绑出默认值，而不是返回 null 让调用方自己去判空.
    /// </summary>
    [Fact]
    public void AllBlank_StillReturnsDefaults()
    {
        var configuration = Build(
            (Path + ":Enabled", string.Empty),
            (Path + ":RetentionDays", string.Empty),
            (Path + ":MaxEntries", string.Empty),
            (Path + ":IntervalHours", string.Empty),
            (Path + ":InitialDelayMinutes", string.Empty),
            (Path + ":DryRun", string.Empty));

        var options = configuration.GetTolerant<ApiIndexRetentionConfig>(Path);

        Assert.NotNull(options);
        var defaults = new ApiIndexRetentionConfig();
        Assert.Equal(defaults.Enabled, options!.Enabled);
        Assert.Equal(defaults.RetentionDays, options.RetentionDays);
        Assert.Equal(defaults.MaxEntries, options.MaxEntries);
        Assert.Equal(defaults.IntervalHours, options.IntervalHours);
        Assert.Equal(defaults.InitialDelayMinutes, options.InitialDelayMinutes);
        Assert.Equal(defaults.DryRun, options.DryRun);
    }

    private static IConfiguration Build(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();
    }
}
