// <copyright file="ParsingSectionGuardTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using System.Text.Json.Nodes;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 配置写入时 <c>Parsing</c> 节的补位测试.
/// </summary>
/// <remarks>
/// 守的是一条"看不见的数据丢失"：配置页只提交七节，如果写入路径把"没提交"当成"要清空"，
/// 用户点一次保存就会把 appsettings.json 里的 CSS/XPath 规则抹掉，而接口返回 success。
/// </remarks>
public class ParsingSectionGuardTests
{
    /// <summary>
    /// body 没有 crawlerConfig 时，要新建节并把当前规则补进去.
    /// </summary>
    [Fact]
    public void PinParsingSection_NoCrawlerSection_CreatesAndPins()
    {
        var root = JsonNode.Parse("{}")!.AsObject();
        var current = CurrentWith("h1.title");

        var pinned = ParsingSectionGuard.PinParsingSection(root, current);

        Assert.True(pinned);
        var rule = root["crawlerConfig"]!["Parsing"]!["SelectorExtraction"]!["Rules"]!.AsArray()[0]!;
        Assert.Equal("title", rule["Name"]!.GetValue<string>());
        Assert.Equal("h1.title", rule["Css"]!.GetValue<string>());
    }

    /// <summary>
    /// body 有 crawlerConfig 但没有 parsing 键时，也要补齐（这正是七节页面的形状）.
    /// </summary>
    [Fact]
    public void PinParsingSection_SevenSectionBody_PinsCurrentRules()
    {
        var root = JsonNode.Parse("""{"crawlerConfig":{"Basic":{"maxDepth":3}}}""")!.AsObject();
        var current = CurrentWith("article .price");

        var pinned = ParsingSectionGuard.PinParsingSection(root, current);

        Assert.True(pinned);

        // 原有节不能被动过
        Assert.Equal(3, root["crawlerConfig"]!["Basic"]!["maxDepth"]!.GetValue<int>());

        var pinnedRules = root["crawlerConfig"]!["Parsing"]!["SelectorExtraction"]!["Rules"]!.AsArray();
        Assert.Single(pinnedRules);
        Assert.Equal("article .price", pinnedRules[0]!["Css"]!.GetValue<string>());
    }

    /// <summary>
    /// body 自己带了 parsing（大小写不同也算带了）时不能再覆盖，否则页面上的改动会被当前值盖掉.
    /// </summary>
    [Fact]
    public void PinParsingSection_ExplicitParsingKey_IsLeftAlone()
    {
        var root = JsonNode.Parse("""
            {"crawlerConfig":{"parsing":{"SelectorExtraction":{"Rules":[]}}}}
            """)!.AsObject();
        var current = CurrentWith("h1");

        var pinned = ParsingSectionGuard.PinParsingSection(root, current);

        Assert.False(pinned);
        Assert.Equal(0, root["crawlerConfig"]!["parsing"]!["SelectorExtraction"]!["Rules"]!.AsArray().Count);
    }

    /// <summary>
    /// crawlerConfig 不是对象（比如写成了字符串）时不猜，交给反序列化报错.
    /// </summary>
    [Fact]
    public void PinParsingSection_MalformedCrawlerSection_DoesNotThrow()
    {
        var root = JsonNode.Parse("""{"crawlerConfig":"oops"}""")!.AsObject();

        var pinned = ParsingSectionGuard.PinParsingSection(root, CurrentWith("h1"));

        Assert.False(pinned);
    }

    /// <summary>
    /// 当前配置为 null 时应补成默认的 Parsing（而不是抛 NRE）.
    /// </summary>
    [Fact]
    public void PinParsingSection_NullCurrent_PinsDefaults()
    {
        var root = JsonNode.Parse("{}")!.AsObject();

        var pinned = ParsingSectionGuard.PinParsingSection(root, null);

        Assert.True(pinned);
        Assert.NotNull(root["crawlerConfig"]!["Parsing"]!["SelectorExtraction"]);
    }

    /// <summary>
    /// FindKey 必须忽略大小写：文件里是 PascalCase，请求体可能是 camelCase.
    /// </summary>
    [Fact]
    public void FindKey_IsCaseInsensitive()
    {
        var obj = JsonNode.Parse("""{"CrawlerConfig":{},"parsing":{}}""")!.AsObject();

        Assert.Equal("CrawlerConfig", ParsingSectionGuard.FindKey(obj, "crawlerConfig"));
        Assert.Equal("parsing", ParsingSectionGuard.FindKey(obj, "Parsing"));
        Assert.Null(ParsingSectionGuard.FindKey(obj, "headless"));
    }

    private static AppCrawlerConfig CurrentWith(string css)
    {
        var config = new AppCrawlerConfig();
        config.CrawlerConfig.Parsing.SelectorExtraction.Rules.Add(new SelectorFieldRule
        {
            Name = "title",
            Css = css,
        });
        return config;
    }
}
