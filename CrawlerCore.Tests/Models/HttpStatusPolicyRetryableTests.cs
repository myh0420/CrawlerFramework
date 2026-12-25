// <copyright file="HttpStatusPolicyRetryableTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Models;

using System.Collections.Generic;
using CrawlerFramework.CrawlerEntity.Models;
using Xunit;

/// <summary>
/// 第 85 项：<c>retryableStatusCodes</c> 白名单接线后的判定.
/// </summary>
/// <remarks>
/// 这批用例的核心不是「白名单能不能匹配」，而是「两种语义交界处不许静默改变行为」：
/// 没表态必须与升级前逐码一致，显式表态必须完全按用户给的集合走。
/// 所以下面每个「表态」用例都配了一条「没表态」的对照。
/// </remarks>
public class HttpStatusPolicyRetryableTests
{
    /// <summary>
    /// 没表态（null）时逐码等于升级前的黑名单：404 不重试、403 与 500 重试.
    /// </summary>
    /// <remarks>
    /// 这三条钉死的是「升级不改行为」。若哪天把默认值改回非空白名单，
    /// 403 会从「重试」变成「不重试」，而这类削弱不会报错、只会表现为反爬成功率下降.
    /// </remarks>
    [Fact]
    public void IsRetryable_WithoutPolicy_KeepsLegacyBlacklist()
    {
        Assert.False(HttpStatusPolicy.IsRetryable(404, null));
        Assert.False(HttpStatusPolicy.IsRetryable(410, null));
        Assert.False(HttpStatusPolicy.IsRetryable(422, null));
        Assert.True(HttpStatusPolicy.IsRetryable(403, null));
        Assert.True(HttpStatusPolicy.IsRetryable(451, null));
        Assert.True(HttpStatusPolicy.IsRetryable(500, null));
        Assert.True(HttpStatusPolicy.IsRetryable(429, null));
    }

    /// <summary>
    /// 空数组与 null 同义：都没表态.
    /// </summary>
    [Fact]
    public void IsRetryable_EmptyPolicy_EqualsNoPolicy()
    {
        var empty = new List<string>();

        Assert.False(HttpStatusPolicy.IsRetryable(404, empty));
        Assert.True(HttpStatusPolicy.IsRetryable(403, empty));
        Assert.True(HttpStatusPolicy.IsRetryable(503, empty));
    }

    /// <summary>
    /// 默认配置项的值就是空数组 —— 升级后不写这项的部署，判据与升级前一致.
    /// </summary>
    [Fact]
    public void Configuration_DefaultRetryableStatusCodes_IsEmpty()
    {
        var config = new CrawlerFramework.CrawlerEntity.Configuration.AdvancedCrawlConfiguration();

        Assert.Empty(config.RetryPolicy.RetryableStatusCodes);
    }

    /// <summary>
    /// 显式白名单 <c>["5xx","429","408"]</c>：三类命中，其余一律不重试 —— 包括原本会重试的 403/451.
    /// </summary>
    [Fact]
    public void IsRetryable_Whitelist_OnlyListedAreRetried()
    {
        var codes = new[] { "5xx", "429", "408" };

        Assert.True(HttpStatusPolicy.IsRetryable(500, codes));
        Assert.True(HttpStatusPolicy.IsRetryable(599, codes));
        Assert.True(HttpStatusPolicy.IsRetryable(429, codes));
        Assert.True(HttpStatusPolicy.IsRetryable(408, codes));

        // 与黑名单结论相反的三个码：白名单下不再重试
        Assert.False(HttpStatusPolicy.IsRetryable(403, codes));
        Assert.False(HttpStatusPolicy.IsRetryable(451, codes));
        Assert.False(HttpStatusPolicy.IsRetryable(401, codes));

        // 两个判据本来就一致的部分不变
        Assert.False(HttpStatusPolicy.IsRetryable(404, codes));
        Assert.False(HttpStatusPolicy.IsRetryable(200, codes));
    }

    /// <summary>
    /// 具体码写法：把 404 列进白名单就要真的重试它 —— 用户的显式要求优先于内置黑名单.
    /// </summary>
    /// <remarks>
    /// 这一条看着别扭，但它保证「白名单」不是「黑名单 + 白名单」的叠加：
    /// 若白名单永远被内置黑名单压着，用户写 404 就永远不生效，且没有任何提示.
    /// </remarks>
    [Fact]
    public void IsRetryable_ExplicitCode_OverridesBuiltInBlacklist()
    {
        var codes = new[] { "404" };

        Assert.True(HttpStatusPolicy.IsRetryable(404, codes));
        Assert.False(HttpStatusPolicy.IsRetryable(403, codes));
        Assert.False(HttpStatusPolicy.IsRetryable(400, codes));
    }

    /// <summary>
    /// 状态码 0（没到 HTTP 层：DNS 失败、连接被拒、超时）不受白名单约束，恒可重试.
    /// </summary>
    /// <remarks>
    /// 这是最容易被写错的一处：一条 <c>["5xx"]</c> 若把 0 判成「不在白名单」，所有网络抖动
    /// 都会变成永久失败 —— 比不配白名单更糟，而且同样不报错.
    /// </remarks>
    [Fact]
    public void IsRetryable_NoResponse_IsAlwaysRetryable()
    {
        var codes = new[] { "5xx" };

        Assert.True(HttpStatusPolicy.IsRetryable(0, codes));
        Assert.True(HttpStatusPolicy.IsRetryable(-1, codes));
    }

    /// <summary>
    /// 整张表都是坏值：退回黑名单，而不是「全都不重试」.
    /// </summary>
    [Fact]
    public void IsRetryable_AllInvalidItems_FallsBackToBlacklist()
    {
        var codes = new[] { "abc", "5x", string.Empty, "  ", "600", "5XX-599" };

        Assert.False(HttpStatusPolicy.IsRetryable(404, codes));
        Assert.True(HttpStatusPolicy.IsRetryable(403, codes));
        Assert.True(HttpStatusPolicy.IsRetryable(500, codes));
    }

    /// <summary>
    /// 有有效项时，坏值只被跳过，不触发整表回落.
    /// </summary>
    [Fact]
    public void IsRetryable_PartiallyInvalid_StillWhitelist()
    {
        var codes = new[] { "abc", "429" };

        Assert.True(HttpStatusPolicy.IsRetryable(429, codes));
        Assert.False(HttpStatusPolicy.IsRetryable(403, codes));
        Assert.False(HttpStatusPolicy.IsRetryable(500, codes));
    }

    /// <summary>
    /// 写法容错：大小写、前后空白；段号只认 1~5.
    /// </summary>
    [Theory]
    [InlineData("5xx", true)]
    [InlineData("5XX", true)]
    [InlineData(" 5xx ", true)]
    [InlineData("429", true)]
    [InlineData(" 429 ", true)]
    [InlineData("4xx", true)]
    [InlineData("6xx", false)]
    [InlineData("0xx", false)]
    [InlineData("5x", false)]
    [InlineData("55x", false)]
    [InlineData("500-599", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsRetryableItem_ParsesDocumentedFormsOnly(string? raw, bool expected)
    {
        Assert.Equal(expected, HttpStatusPolicy.IsRetryableItem(raw));
    }
}
