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

    private SelectorExtractor CreateExtractor(SelectorFieldRule rule, bool adaptive = true)
    {
        var config = new SelectorExtractionConfig
        {
            Enabled = true,
            Adaptive = adaptive,
            MinScore = 0.55,
            FingerprintPath = this.fingerprintPath,
            Rules = [rule],
        };

        var store = new FileSelectorFingerprintStore(this.fingerprintPath, 100, NullLogger<FileSelectorFingerprintStore>.Instance);
        return new SelectorExtractor(config, store, NullLogger.Instance);
    }
}