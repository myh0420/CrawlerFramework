// <copyright file="RobotsTxtTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Robots;

using System;
using CrawlerFramework.CrawlerCore.Robots;
using Xunit;

/// <summary>
/// robots.txt 的 Crawl-delay 解析测试.
/// </summary>
public class RobotsTxtTests
{
    /// <summary>
    /// <c>*</c> 组声明的值能被读到.
    /// </summary>
    [Fact]
    public void CrawlDelay_StarGroup_IsParsed()
    {
        var robots = new RobotsTxt("User-agent: *\nDisallow: /admin\nCrawl-delay: 5\n");

        Assert.Equal(TimeSpan.FromSeconds(5), robots.GetCrawlDelay());
    }

    /// <summary>
    /// 精确 UA 组优先于 <c>*</c> 组.
    /// </summary>
    [Fact]
    public void CrawlDelay_SpecificAgent_OverridesStarGroup()
    {
        var robots = new RobotsTxt(
            "User-agent: *\nCrawl-delay: 10\n\nUser-agent: MyBot\nCrawl-delay: 2\n");

        Assert.Equal(TimeSpan.FromSeconds(2), robots.GetCrawlDelay("MyBot"));
        Assert.Equal(TimeSpan.FromSeconds(10), robots.GetCrawlDelay("*"));
    }

    /// <summary>
    /// 同组多个声明取最大值.
    /// </summary>
    [Fact]
    public void CrawlDelay_MultipleInSameGroup_TakesTheLargerOne()
    {
        var robots = new RobotsTxt("User-agent: *\nCrawl-delay: 1\nCrawl-delay: 7\n");

        Assert.Equal(TimeSpan.FromSeconds(7), robots.GetCrawlDelay());
    }

    /// <summary>
    /// 没有声明时返回 null，而不是 0 或默认值.
    /// </summary>
    [Fact]
    public void CrawlDelay_Absent_ReturnsNull()
    {
        var robots = new RobotsTxt("User-agent: *\nAllow: /\n");

        Assert.Null(robots.GetCrawlDelay());
    }

    /// <summary>
    /// 非法值（负数、0、超上限、非数字）都被忽略，不会变成"零间隔".
    /// </summary>
    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("999999")]
    public void CrawlDelay_InvalidValue_IsIgnored(string raw)
    {
        var robots = new RobotsTxt($"User-agent: *\nCrawl-delay: {raw}\n");

        Assert.Null(robots.GetCrawlDelay());
    }

    /// <summary>
    /// 小数秒与行尾注释都要能解析.
    /// </summary>
    [Fact]
    public void CrawlDelay_DecimalValueWithComment_IsParsed()
    {
        var robots = new RobotsTxt("User-agent: *\nCrawl-delay: 0.5 # 保守一点\n");

        Assert.Equal(TimeSpan.FromMilliseconds(500), robots.GetCrawlDelay());
    }
}
