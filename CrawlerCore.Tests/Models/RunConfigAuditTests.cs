// <copyright file="RunConfigAuditTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Models;

using System;
using System.Linq;
using System.Reflection;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using Xunit;

/// <summary>
/// 请求体字段分档（生效 / 只认 appsettings）的测试.
/// </summary>
/// <remarks>
/// 这组测试的目的不是验证某个具体行为，而是**防止再出现"加了字段却没人接线"**：
/// 请求体有 30 多个字段，静默忽略一个，用户只会看到"我配了但没用"，然后去读代码。
/// </remarks>
public class RunConfigAuditTests
{
    private static PropertyInfo[] RequestProperties =>
        typeof(AdvancedCrawlConfiguration)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance);

    /// <summary>
    /// 请求体的每一个公共属性都必须被分档，不许有"沉默的大多数".
    /// </summary>
    [Fact]
    public void EveryRequestPropertyIsClassified()
    {
        var uncovered = RequestProperties
            .Where(p => !RunConfigAudit.IsCovered(p.Name))
            .Select(p => p.Name)
            .ToArray();

        Assert.True(
            uncovered.Length == 0,
            $"请求体里有字段没被分档（既不在 Applied 也不在 Ignored）：{string.Join(", ", uncovered)}");
    }

    /// <summary>
    /// 两张表不能重叠：一个字段要么生效、要么不生效.
    /// </summary>
    [Fact]
    public void AppliedAndIgnoredAreDisjoint()
    {
        var overlap = RunConfigAudit.Applied
            .Intersect(RunConfigAudit.Ignored, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Empty(overlap);
    }

    /// <summary>
    /// 表里写的名字必须是请求体上真实存在的属性（防手滑写错名字后永远匹配不上）.
    /// </summary>
    [Fact]
    public void EveryAuditNameIsARealProperty()
    {
        var names = RequestProperties.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string name in RunConfigAudit.Applied.Concat(RunConfigAudit.Ignored))
        {
            Assert.True(names.Contains(name), $"分档表里的 {name} 不是请求体的属性");
        }
    }

    /// <summary>
    /// 本轮新接线的字段必须在"生效"档里.
    /// </summary>
    [Theory]
    [InlineData(nameof(AdvancedCrawlConfiguration.PerDomainMaxConcurrency))]
    [InlineData(nameof(CrawlConfiguration.MaxPages))]
    [InlineData(nameof(CrawlConfiguration.AllowedDomains))]
    [InlineData(nameof(CrawlConfiguration.BlockedPatterns))]
    [InlineData(nameof(CrawlConfiguration.TimeoutSeconds))]
    [InlineData(nameof(CrawlConfiguration.SeedUrls))]
    [InlineData(nameof(CrawlConfiguration.FollowRedirects))]
    [InlineData(nameof(AdvancedCrawlConfiguration.ProxySettings))]
    [InlineData(nameof(AdvancedCrawlConfiguration.EnableJavascript))]
    [InlineData(nameof(AdvancedCrawlConfiguration.JavascriptWaitForSelectors))]
    [InlineData(nameof(AdvancedCrawlConfiguration.JavascriptTimeoutSeconds))]
    [InlineData(nameof(AdvancedCrawlConfiguration.IncludeRawData))]
    [InlineData(nameof(AdvancedCrawlConfiguration.EnableCompression))]
    [InlineData(nameof(AdvancedCrawlConfiguration.RetryPolicy))]
    [InlineData(nameof(AdvancedCrawlConfiguration.RedirectPolicy))]
    [InlineData(nameof(AdvancedCrawlConfiguration.EnableAntiBotDetection))]
    public void NewlyWiredFieldsAreMarkedApplied(string propertyName)
    {
        Assert.Contains(propertyName, RunConfigAudit.Applied);
        Assert.DoesNotContain(propertyName, RunConfigAudit.Ignored);
    }

    /// <summary>
    /// 已知只认 appsettings 的字段不能悄悄变成"生效".
    /// </summary>
    [Theory]
    [InlineData(nameof(CrawlConfiguration.StorageType))]
    public void KnownIgnoredFieldsStayIgnored(string propertyName)
    {
        Assert.Contains(propertyName, RunConfigAudit.Ignored);
        Assert.DoesNotContain(propertyName, RunConfigAudit.Applied);
    }
}
