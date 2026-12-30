// <copyright file="SelectorExtractorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Extractor;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.Extractors;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Diagnostics;
using CrawlerFramework.CrawlerEntity.Models;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 配置驱动的字段抽取与选择器失效自愈.
/// </summary>
public sealed class SelectorExtractorTests : IDisposable
{
    private readonly string directory;

    private readonly string fingerprintPath;

    /// <summary>
    /// Initializes a new instance of the <see cref="SelectorExtractorTests"/> class.
    /// </summary>
    public SelectorExtractorTests()
    {
        this.directory = Path.Combine(Path.GetTempPath(), "crawler-selector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this.directory);
        this.fingerprintPath = Path.Combine(this.directory, "fingerprints.json");
    }

    /// <summary>
    /// 正常情况：按 XPath 取文本.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_ByXPath_ReturnsText()
    {
        var extractor = this.CreateExtractor(Rule("price", "//div[@class='price']"));

        var result = await extractor.ExtractAsync(
            Load("<html><body><div class=\"price\"> ¥99 </div></body></html>"),
            Page("https://a.test/p/1"));

        Assert.Equal("¥99", result.Data["price"]);
        Assert.Equal("exact", result.Data["price__match"]);
    }

    /// <summary>
    /// 取属性而不是文本.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_Attribute_ReturnsAttributeValue()
    {
        var extractor = this.CreateExtractor(Rule("detail", "//a[@class='detail']", attribute: "href"));

        var result = await extractor.ExtractAsync(
            Load("<html><body><a class=\"detail\" href=\"/item/9\">详情</a></body></html>"),
            Page("https://a.test/p/1"));

        Assert.Equal("/item/9", result.Data["detail"]);
    }

    /// <summary>
    /// 多值字段返回列表.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_Multiple_ReturnsList()
    {
        var extractor = this.CreateExtractor(Rule("tags", "//span[@class='tag']", multiple: true));

        var result = await extractor.ExtractAsync(
            Load("<html><body><span class=\"tag\">甲</span><span class=\"tag\">乙</span></body></html>"),
            Page("https://a.test/p/1"));

        var tags = Assert.IsType<List<string>>(result.Data["tags"]);
        Assert.Equal(new[] { "甲", "乙" }, tags);
    }

    /// <summary>
    /// 站点改版：class 变了、外层多包一层 div，靠指纹重新定位.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_ClassRenamed_RelocatesByFingerprint()
    {
        var extractor = this.CreateExtractor(Rule("price", "//div[@class='price']"));

        await extractor.ExtractAsync(
            Load("<html><body><div class=\"product\"><h1>声纹鉴定</h1><div class=\"price\">¥99</div></div></body></html>"),
            Page("https://a.test/p/1"));

        // 换一个 store 实例，确保走的是落盘后的指纹而不是内存状态
        var reloaded = this.CreateExtractor(Rule("price", "//div[@class='price']"));
        var result = await reloaded.ExtractAsync(
            Load("<html><body><div class=\"wrapper\"><div class=\"product\"><h2>声纹鉴定</h2><div class=\"price-v2\">¥128</div></div></div></body></html>"),
            Page("https://a.test/p/2"));

        Assert.Equal("¥128", result.Data["price"]);
        Assert.Equal("adaptive", result.Data["price__match"]);
    }

    /// <summary>
    /// 结构没动、只是 class 改了：优先复用上次的绝对路径.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_PathStillValid_ReusesLastGoodPath()
    {
        var extractor = this.CreateExtractor(Rule("price", "//div[@class='price']"));
        await extractor.ExtractAsync(
            Load("<html><body><div class=\"product\"><h1>声纹鉴定</h1><div class=\"price\">¥99</div></div></body></html>"),
            Page("https://a.test/p/1"));

        var reloaded = this.CreateExtractor(Rule("price", "//div[@class='price']"));
        var result = await reloaded.ExtractAsync(
            Load("<html><body><div class=\"product\"><h1>声纹鉴定</h1><div class=\"price-v2\">¥128</div></div></body></html>"),
            Page("https://a.test/p/2"));

        Assert.Equal("¥128", result.Data["price"]);
        Assert.Equal("lastGood", result.Data["price__match"]);
    }

    /// <summary>
    /// 关掉自适应后只报未命中，不乱猜.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_AdaptiveDisabled_ReportsMiss()
    {
        var adaptive = this.CreateExtractor(Rule("price", "//div[@class='price']"));
        await adaptive.ExtractAsync(
            Load("<html><body><div class=\"price\">¥99</div></body></html>"),
            Page("https://a.test/p/1"));

        var strict = this.CreateExtractor(Rule("price", "//div[@class='price']"), adaptive: false);
        var result = await strict.ExtractAsync(
            Load("<html><body><div class=\"price-v2\">¥128</div></body></html>"),
            Page("https://a.test/p/2"));

        Assert.False(result.Data.ContainsKey("price"));
        Assert.Equal("miss", result.Data["price__match"]);
    }

    /// <summary>
    /// 指纹能落盘并被另一个实例读回.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task FingerprintStore_RoundTrips()
    {
        var node = Load("<html><body><div class=\"price\">¥99</div></body></html>").DocumentNode.SelectSingleNode("//div");
        var fingerprint = ElementFingerprintMatcher.Create(node, "a.test", "price");

        var store = new FileSelectorFingerprintStore(this.fingerprintPath, 100, NullLogger<FileSelectorFingerprintStore>.Instance);
        await store.SaveAsync(fingerprint);

        var reopened = new FileSelectorFingerprintStore(this.fingerprintPath, 100, NullLogger<FileSelectorFingerprintStore>.Instance);
        var loaded = await reopened.GetAsync("a.test", "price");

        Assert.NotNull(loaded);
        Assert.Equal("/html[1]/body[1]/div[1]", loaded!.LastGoodXPath);
        Assert.Equal(["price"], loaded.ClassTokens);
    }

    /// <summary>
    /// 命中统计要能回答"这条规则还准不准"：一次直接命中 + 一次未命中，两边都要记到同一（域名 + 规则）上.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_FeedsHitDiagnostics_ExactAndMiss()
    {
        var diagnostics = new SelectorHitDiagnostics();
        var extractor = this.CreateExtractor(Rule("price", "//div[@class='price']"), diagnostics: diagnostics);

        await extractor.ExtractAsync(
            Load("<html><body><div class=\"price\">¥99</div></body></html>"),
            Page("https://a.test/p/1"));
        await extractor.ExtractAsync(
            Load("<html><body><p>页面改版了</p></body></html>"),
            Page("https://a.test/p/2"));

        var snapshot = diagnostics.Snapshot();
        var rule = Assert.Single(snapshot.Rules);

        Assert.Equal("a.test", rule.Host);
        Assert.Equal("price", rule.Rule);
        Assert.Equal(2, rule.Attempts);
        Assert.Equal(1, rule.Exact);
        Assert.Equal(1, rule.Misses);
        Assert.Equal(0.5d, rule.HitRate);
        Assert.Equal("https://a.test/p/2", rule.LastUrl);
    }

    /// <summary>
    /// CSS 规则走同一条抽取路径：能取到值，命中方式照样记 exact.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_ByCss_ReturnsText()
    {
        var extractor = this.CreateExtractor(CssRule("price", "#main .price"));

        var result = await extractor.ExtractAsync(
            Load("<html><body><div id=\"main\"><span class=\"price\">¥99</span></div></body></html>"),
            Page("https://a.test/p/1"));

        Assert.Equal("¥99", result.Data["price"]);
        Assert.Equal("exact", result.Data["price__match"]);
    }

    /// <summary>
    /// CSS 规则也能取属性（浏览器里复制的选择器 + href 是最常见的组合）.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_ByCss_WithAttributeAndMultiple()
    {
        var extractor = this.CreateExtractor(CssRule("links", "a.item[href^='/p/']", attribute: "href", multiple: true));

        var result = await extractor.ExtractAsync(
            Load("<html><body><a class=\"item\" href=\"/p/1\">1</a><a class=\"item\" href=\"/p/2\">2</a><a class=\"item\" href=\"/x/3\">3</a></body></html>"),
            Page("https://a.test/list"));

        var links = Assert.IsType<List<string>>(result.Data["links"]);
        Assert.Equal(new[] { "/p/1", "/p/2" }, links);
    }

    /// <summary>
    /// 站点改版后 CSS 也会失效，指纹自愈对 CSS 规则同样生效.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_CssRuleAfterRedesign_UsesFingerprint()
    {
        var extractor = this.CreateExtractor(CssRule("price", ".price"));
        await extractor.ExtractAsync(
            Load("<html><body><div class=\"product\"><h1>声纹鉴定</h1><div class=\"price\">¥99</div></div></body></html>"),
            Page("https://a.test/p/1"));

        var reloaded = this.CreateExtractor(CssRule("price", ".price"));
        var result = await reloaded.ExtractAsync(
            Load("<html><body><div class=\"wrapper\"><div class=\"product\"><h2>声纹鉴定</h2><div class=\"price-v2\">¥128</div></div></div></body></html>"),
            Page("https://a.test/p/2"));

        Assert.Equal("¥128", result.Data["price"]);
        Assert.Equal("adaptive", result.Data["price__match"]);
    }

    /// <summary>
    /// 写错的 CSS 是配置错，必须显式报出来，不能悄悄当成"未命中"（那会被误读成站点改版）.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_InvalidCss_ReportsErrorAndDiagnostics()
    {
        var diagnostics = new SelectorHitDiagnostics();
        var extractor = this.CreateExtractor(CssRule("price", "div:has(a)"), diagnostics: diagnostics);

        var result = await extractor.ExtractAsync(
            Load("<html><body><div class=\"price\">¥99</div></body></html>"),
            Page("https://a.test/p/1"));

        Assert.False(result.Data.ContainsKey("price"));
        Assert.False(result.Data.ContainsKey("price__match"));
        var error = Assert.IsType<string>(result.Data["price__error"]);
        Assert.Contains(":has", error, StringComparison.Ordinal);

        var stat = Assert.Single(diagnostics.Snapshot().Rules);
        Assert.Equal(1, stat.Errors);
        Assert.Equal(0, stat.Misses);
        // 配置错不算"连续未命中"，否则一条写错的选择器会被报警成站点改版
        Assert.Equal(0, stat.ConsecutiveMisses);
    }

    /// <summary>
    /// 改版后同层留了个结构很像的"价格区"说明文字：自愈不能把它当价格.
    /// </summary>
    /// <remarks>
    /// 这是实测踩到的真故障：<c>.price</c> 连续 miss 后，lastGood/adaptive 把
    /// <c>&lt;div class="label"&gt;价格区…&lt;/div&gt;</c> 认成价格节点，命中率 100%、
    /// 取到的却不是价格。修法是把"结构像、内容不像"判成 suspect，按未命中处理。
    /// </remarks>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_RescuedToWrongNode_ReportsSuspectAndSkipsValue()
    {
        var diagnostics = new SelectorHitDiagnostics();
        var extractor = this.CreateExtractor(Rule("price", "//div[@class='price']"), diagnostics: diagnostics);
        await extractor.ExtractAsync(
            Load("<html><body><div class=\"product\"><div class=\"price\">¥99</div></div></body></html>"),
            Page("https://a.test/p/1"));

        var suspectDiagnostics = new SelectorHitDiagnostics();
        var reloaded = this.CreateExtractor(Rule("price", "//div[@class='price']"), diagnostics: suspectDiagnostics);
        var result = await reloaded.ExtractAsync(
            Load("<html><body><div class=\"product\"><div class=\"label\">价格区（此处省略二十个字的说明文案用于拉长文本）</div></div></body></html>"),
            Page("https://a.test/p/2"));

        // 宁可没有值，也不能把说明文字当价格存下来
        Assert.False(result.Data.ContainsKey("price"));
        Assert.Equal("suspect", result.Data["price__match"]);

        var stat = Assert.Single(suspectDiagnostics.Snapshot().Rules);
        Assert.Equal(1, stat.Suspects);
        Assert.Equal(1, stat.ConsecutiveMisses);
        Assert.Equal(0, stat.Exact + stat.LastGood + stat.Adaptive);
    }

    /// <summary>
    /// 真的只是换了 class、文本形态没变时，自愈照旧放行.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_RescuedTextStillPlausible_KeepsValue()
    {
        var extractor = this.CreateExtractor(Rule("price", "//div[@class='price']"));
        await extractor.ExtractAsync(
            Load("<html><body><div class=\"product\"><div class=\"price\">¥99</div></div></body></html>"),
            Page("https://a.test/p/1"));

        var reloaded = this.CreateExtractor(Rule("price", "//div[@class='price']"));
        var result = await reloaded.ExtractAsync(
            Load("<html><body><div class=\"product\"><div class=\"price-v2\">¥128</div></div></body></html>"),
            Page("https://a.test/p/2"));

        Assert.Equal("¥128", result.Data["price"]);
        Assert.NotEqual("suspect", result.Data["price__match"]);
    }

    /// <summary>
    /// 字段形态本来就会大改（如库存数量）时，可以关掉可信度校验.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_ValidateRescuedTextDisabled_AcceptsAnyRescue()
    {
        var first = this.CreateExtractor(Rule("price", "//div[@class='price']"));
        await first.ExtractAsync(
            Load("<html><body><div class=\"product\"><div class=\"price\">¥99</div></div></body></html>"),
            Page("https://a.test/p/1"));

        var lenient = this.CreateExtractor(
            Rule("price", "//div[@class='price']"),
            validateRescuedText: false);
        var result = await lenient.ExtractAsync(
            Load("<html><body><div class=\"product\"><div class=\"label\">价格区（此处省略二十个字的说明文案用于拉长文本）</div></div></body></html>"),
            Page("https://a.test/p/2"));

        Assert.NotEqual("suspect", result.Data["price__match"]);
        Assert.True(result.Data.ContainsKey("price"));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.directory))
            {
                Directory.Delete(this.directory, true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private static SelectorFieldRule Rule(string name, string xpath, string? attribute = null, bool multiple = false)
        => new() { Name = name, XPath = xpath, Attribute = attribute, Multiple = multiple };

    private static SelectorFieldRule CssRule(string name, string css, string? attribute = null, bool multiple = false)
        => new() { Name = name, Css = css, Attribute = attribute, Multiple = multiple };

    private static HtmlDocument Load(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        return document;
    }

    private static DownloadResult Page(string url) => new()
    {
        Url = url,
        ContentType = "text/html",
        IsSuccess = true,
        StatusCode = 200,
    };

    private SelectorExtractor CreateExtractor(SelectorFieldRule rule, bool adaptive = true, SelectorHitDiagnostics? diagnostics = null, bool validateRescuedText = true)
    {
        var config = new SelectorExtractionConfig
        {
            Enabled = true,
            Adaptive = adaptive,
            MinScore = 0.55,
            ValidateRescuedText = validateRescuedText,
            FingerprintPath = this.fingerprintPath,
            Rules = [rule],
        };

        var store = new FileSelectorFingerprintStore(this.fingerprintPath, 100, NullLogger<FileSelectorFingerprintStore>.Instance);
        return new SelectorExtractor(config, store, NullLogger.Instance, diagnostics);
    }
}