// <copyright file="AdvancedParserSelectorRefreshTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Parser;

using CrawlerFramework.CrawlerCore.Extractors;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerParser;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 字段抽取规则热生效的解析器回归测试.
/// </summary>
/// <remarks>
/// 真实场景：用户在配置页加了一条 <c>.author-name</c> 规则、点保存、点开始，
/// 同一进程里必须立刻抽到 <c>author</c>。第 106 项实测时它缺席，要重启才有。
/// </remarks>
public class AdvancedParserSelectorRefreshTests
{
    private const string Html = """
        <html><head><title>Rule</title></head>
        <body><h1 class="title">Hello</h1><div class="author-name">A Author</div></body></html>
        """;

    /// <summary>
    /// 同一进程内把规则从"空"换成"一条 CSS 规则"，下一次解析就要有字段.
    /// </summary>
    [Fact]
    public async Task ParseAsync_RulesChangedWithoutRestart_TakesEffectOnNextParse()
    {
        var store = TempFingerprintStore();
        var current = new SelectorExtractionConfig { Enabled = false };
        var parser = BuildParser(store, () => current);

        var first = await parser.ParseAsync(Page());
        Assert.False(first.ExtractedData.ContainsKey("author"));

        // 相当于用户在配置页里加了规则并保存
        current = new SelectorExtractionConfig { Enabled = true };
        current.Rules.Add(new SelectorFieldRule { Name = "author", Css = ".author-name" });

        var second = await parser.ParseAsync(Page());

        Assert.True(second.ExtractedData.ContainsKey("author"));
        Assert.Equal("A Author", second.ExtractedData["author"]?.ToString());
    }

    /// <summary>
    /// 反过来：规则被清空后，下一次解析不该再产出旧字段（不能靠"曾经建过"一直抽下去）.
    /// </summary>
    [Fact]
    public async Task ParseAsync_RulesCleared_StopsExtracting()
    {
        var store = TempFingerprintStore();
        var current = new SelectorExtractionConfig { Enabled = true };
        current.Rules.Add(new SelectorFieldRule { Name = "author", Css = ".author-name" });
        var parser = BuildParser(store, () => current);

        var first = await parser.ParseAsync(Page());
        Assert.True(first.ExtractedData.ContainsKey("author"));

        current = new SelectorExtractionConfig { Enabled = true };

        var second = await parser.ParseAsync(Page());
        Assert.False(second.ExtractedData.ContainsKey("author"));
    }

    /// <summary>
    /// 变化源一直返回同一个对象（没人改配置）时结果必须稳定，不能每页重建.
    /// </summary>
    [Fact]
    public async Task ParseAsync_StableConfig_KeepsWorking()
    {
        var store = TempFingerprintStore();
        var current = new SelectorExtractionConfig { Enabled = true };
        current.Rules.Add(new SelectorFieldRule { Name = "title", Css = "h1.title" });
        var parser = BuildParser(store, () => current);

        for (var i = 0; i < 3; i++)
        {
            var result = await parser.ParseAsync(Page());
            Assert.Equal("Hello", result.ExtractedData["title"]?.ToString());
        }
    }

    private static AdvancedParser BuildParser(
        ISelectorFingerprintStore store,
        Func<SelectorExtractionConfig?> provider) =>
        new (
            NullLogger<AdvancedParser>.Instance,
            selectorConfig: provider(),
            fingerprintStore: store,
            selectorConfigProvider: provider);

    private static DownloadResult Page() => new ()
    {
        Url = "https://example.com/rule",
        Content = Html,
        ContentType = "text/html",
        StatusCode = 200,
        IsSuccess = true,
    };

    private static FileSelectorFingerprintStore TempFingerprintStore()
    {
        var path = Path.Combine(Path.GetTempPath(), "cf107-" + Guid.NewGuid().ToString("N") + ".json");
        return new FileSelectorFingerprintStore(path, 100, NullLogger<FileSelectorFingerprintStore>.Instance);
    }
}

