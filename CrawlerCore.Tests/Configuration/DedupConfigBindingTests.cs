// <copyright file="DedupConfigBindingTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

using System.Text.Json;
using CrawlerFramework.CrawlerCore.Dedup;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 配置文件里的去重段能被读懂：JSON → <see cref="CrawlerConfigSection"/> → 运行级配置 → 解析器.
/// </summary>
/// <remarks>
/// 这里用 System.Text.Json 绑定，而不是 Microsoft.Extensions.Configuration：
/// 后者在测试项目里没有引用，而 appsettings 的绑定结果取决于同一批属性名，
/// 所以这条测试保证的是"属性名与映射正确"，绑定框架本身不在覆盖范围内——这一点必须写明，
/// 否则容易把"映射对了"误读成"配置链路端到端都验过了"。
/// </remarks>
public sealed class DedupConfigBindingTests
{
    private const string Json = """
    {
      "DataProcessing": {
        "removeDuplicateContent": true,
        "minDuplicateChars": 300,
        "dedupScope": "host",
        "dedupHostRules": [
          { "host": "news.example.com", "minDuplicateChars": 2000 },
          { "host": "*.example.com", "scope": "global" },
          { "host": "skip.test", "enabled": false },
          { "host": "   " }
        ]
      }
    }
    """;

    /// <summary>
    /// 站点规则经映射后字段不丢；空站点规则被丢弃.
    /// </summary>
    [Fact]
    public void JsonSection_MapsDedupRulesIntoEngineConfig()
    {
        var section = JsonSerializer.Deserialize<CrawlerConfigSection>(
            Json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(section);
        Assert.Equal("host", section!.DataProcessing.DedupScope);
        Assert.Equal(4, section.DataProcessing.DedupHostRules.Count);

        var config = section.ToAdvancedCrawlConfiguration();
        var settings = config.DataCleaningSettings;

        Assert.Equal("host", settings.DedupScope);
        Assert.Equal(300, settings.MinDuplicateChars);

        // 空白站点名在映射时被过滤掉
        Assert.Equal(3, settings.DedupHostRules.Count);
        Assert.Equal(new DedupHostRule("news.example.com", null, 2000, null), settings.DedupHostRules[0]);
        Assert.Equal("global", settings.DedupHostRules[1].Scope);
        Assert.False(settings.DedupHostRules[2].Enabled);
    }

    /// <summary>
    /// 映射出来的规则交给解析器后行为正确：站点换阈值、站点改范围、站点关开关.
    /// </summary>
    [Fact]
    public void MappedRules_ResolveAsConfigured()
    {
        var section = JsonSerializer.Deserialize<CrawlerConfigSection>(
            Json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var resolver = new DedupPolicyResolver(section.ToAdvancedCrawlConfiguration().DataCleaningSettings);

        Assert.Equal(2000, resolver.Resolve("https://news.example.com/a").MinChars);
        Assert.False(resolver.Resolve("https://blog.example.com/a").GroupByHost);
        Assert.False(resolver.Resolve("https://skip.test/a").Enabled);

        // 没有命中的站点继承全局：scope=host
        var plain = resolver.Resolve("https://plain.test/a");
        Assert.Equal(300, plain.MinChars);
        Assert.True(plain.GroupByHost);
        Assert.True(plain.Enabled);
    }
}