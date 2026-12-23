// <copyright file="RetryAfterHeaderTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Models;

using System;
using System.Globalization;
using CrawlerFramework.CrawlerEntity.Models;
using Xunit;

/// <summary>
/// <c>Retry-After</c> 解析：两种合法写法，加上一批非法值.
/// </summary>
public class RetryAfterHeaderTests
{
    /// <summary>
    /// 最常见的 delta-seconds 形式.
    /// </summary>
    [Theory]
    [InlineData("120", 120)]
    [InlineData("4", 4)]
    [InlineData("2.5", 2.5)]
    [InlineData(" 30 ", 30)]
    public void TryParse_DeltaSeconds_ReturnsSeconds(string raw, double expected)
    {
        Assert.True(RetryAfterHeader.TryParse(raw, out var seconds));
        Assert.Equal(expected, seconds, 3);
    }

    /// <summary>
    /// HTTP-date 形式按当前 UTC 时间做差.
    /// </summary>
    [Fact]
    public void TryParse_HttpDate_ReturnsRemainingSeconds()
    {
        var retryAt = DateTimeOffset.UtcNow.AddSeconds(30);
        var raw = retryAt.ToString("R", CultureInfo.InvariantCulture);

        Assert.True(RetryAfterHeader.TryParse(raw, out var seconds));
        Assert.InRange(seconds, 25, 31);
    }

    /// <summary>
    /// 时间点已经过去：站点要的是"现在就重试"，不该被当成一个约束.
    /// </summary>
    [Fact]
    public void TryParse_HttpDateInPast_IsIgnored()
    {
        var raw = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("R", CultureInfo.InvariantCulture);

        Assert.False(RetryAfterHeader.TryParse(raw, out var seconds));
        Assert.Equal(0, seconds);
    }

    /// <summary>
    /// 非法值一律忽略：解析失败不能让调用方收到 0 或负数去当"立即重试"用.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1e99999")]
    public void TryParse_InvalidValue_ReturnsFalse(string? raw)
    {
        Assert.False(RetryAfterHeader.TryParse(raw, out var seconds));
        Assert.Equal(0, seconds);
    }

    /// <summary>
    /// 解析层不收敛上限：域名冷却和下载器重试各有自己的封顶.
    /// </summary>
    [Fact]
    public void TryParse_HugeValue_IsReturnedAsIs()
    {
        Assert.True(RetryAfterHeader.TryParse("86400", out var seconds));
        Assert.Equal(86400, seconds, 3);
    }
}
