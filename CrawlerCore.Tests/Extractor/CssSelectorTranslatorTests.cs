// <copyright file="CssSelectorTranslatorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Extractor;

using System.Collections.Generic;
using CrawlerFramework.CrawlerCore.Extractors;
using HtmlAgilityPack;
using Xunit;

/// <summary>
/// CSS → XPath 翻译：翻译出来的表达式要真能在 HtmlAgilityPack 上选出同一批节点，
/// 而不是"字符串看着对"。不支持的选择器必须明确报错。
/// </summary>
public sealed class CssSelectorTranslatorTests
{
    private const string Page = @"<html><body>
        <div id=""main"" class=""product card"">
            <h1 class=""title"">声纹鉴定</h1>
            <span class=""price"" data-kind=""sale"" data-code=""p-99"">¥99</span>
            <span class=""price old"" data-kind=""list"">¥128</span>
            <a class=""detail"" href=""/item/9"">详情</a>
            <a class=""detail ad"" href=""/item/10"">广告</a>
        </div>
        <ul><li class=""tag"">甲</li><li class=""tag"">乙</li><li class=""tag"">丙</li></ul>
        <p>尾注</p><p class=""note"">附注</p>
    </body></html>";

    /// <summary>
    /// 类选择器必须整词匹配，别让 .price 命中 .price-v2；后代关系要翻译成 //.
    /// </summary>
    [Fact]
    public void Translate_DescendantAndClass_SelectsOnlyWholeToken()
    {
        var xpath = Translate("#main .price");

        var nodes = Load().DocumentNode.SelectNodes(xpath);

        Assert.NotNull(nodes);
        Assert.Equal(2, nodes!.Count);
    }

    /// <summary>
    /// 只写类名（省略标签）等价于 *.
    /// </summary>
    [Fact]
    public void Translate_ClassOnly_TreatedAsAnyTag()
    {
        var nodes = Load().DocumentNode.SelectNodes(Translate(".title"));

        Assert.Single(nodes!);
        Assert.Equal("h1", nodes![0].Name);
    }

    /// <summary>
    /// 子代 &gt; 必须只取直接子元素，不能连孙辈一起抓.
    /// </summary>
    [Fact]
    public void Translate_ChildCombinator_OnlyDirectChildren()
    {
        var nodes = Load().DocumentNode.SelectNodes(Translate("div > span.price"));

        Assert.Equal(2, nodes!.Count);
    }

    /// <summary>
    /// 属性运算符：^= 前缀、$= 后缀、*= 包含、~= 词、= 精确、|= 连字符前缀.
    /// </summary>
    /// <param name="selector">CSS 选择器.</param>
    /// <param name="expected">期望匹配个数.</param>
    [Theory]
    [InlineData("span[data-kind]", 2)]
    [InlineData("span[data-kind='sale']", 1)]
    [InlineData("span[data-kind=\"sale\"]", 1)]
    [InlineData("span[data-code^='p-']", 1)]
    [InlineData("span[data-code$='99']", 1)]
    [InlineData("span[data-code*='-9']", 1)]
    [InlineData("span[class~='old']", 1)]
    [InlineData("span[data-kind|=sale]", 1)]
    public void Translate_AttributeOperators(string selector, int expected)
    {
        var nodes = Load().DocumentNode.SelectNodes(Translate(selector));

        Assert.Equal(expected, nodes?.Count ?? 0);
    }

    /// <summary>
    /// 序号伪类：nth-child / first-child / last-child.
    /// </summary>
    /// <param name="selector">CSS 选择器.</param>
    /// <param name="expectedText">期望命中的文本.</param>
    [Theory]
    [InlineData("ul li:nth-child(2)", "乙")]
    [InlineData("ul li:first-child", "甲")]
    [InlineData("ul li:last-child", "丙")]
    public void Translate_NthChild(string selector, string expectedText)
    {
        var nodes = Load().DocumentNode.SelectNodes(Translate(selector));

        Assert.Single(nodes!);
        Assert.Equal(expectedText, nodes![0].InnerText);
    }

    /// <summary>
    /// odd / even 要按"第几个孩子"算：odd 命中第 1、3 个，even 命中第 2 个.
    /// </summary>
    [Fact]
    public void Translate_NthChildOddAndEven()
    {
        var odd = Load().DocumentNode.SelectNodes(Translate("ul li:nth-child(odd)"));
        var even = Load().DocumentNode.SelectNodes(Translate("ul li:nth-child(even)"));

        Assert.Equal(2, odd!.Count);
        Assert.Equal("甲", odd[0].InnerText);
        Assert.Equal("丙", odd[1].InnerText);
        Assert.Single(even!);
        Assert.Equal("乙", even![0].InnerText);
    }

    /// <summary>
    /// :not 要能排除带某个类的元素（广告链接）。
    /// </summary>
    [Fact]
    public void Translate_NotPseudo_ExcludesClass()
    {
        var nodes = Load().DocumentNode.SelectNodes(Translate("a.detail:not(.ad)"));

        Assert.Single(nodes!);
        Assert.Equal("/item/9", nodes![0].GetAttributeValue("href", string.Empty));
    }

    /// <summary>
    /// 相邻兄弟 + 只取紧邻那个，一般兄弟 ~ 取后面所有同标签兄弟.
    /// </summary>
    [Fact]
    public void Translate_SiblingCombinators()
    {
        var adjacent = Load().DocumentNode.SelectNodes(Translate("span.price + a"));
        var general = Load().DocumentNode.SelectNodes(Translate("span.price ~ a"));

        Assert.Single(adjacent!);
        Assert.Equal("/item/9", adjacent![0].GetAttributeValue("href", string.Empty));
        Assert.Equal(2, general!.Count);
    }

    /// <summary>
    /// 逗号分组要翻译成 XPath 的 |，两组都要能选中.
    /// </summary>
    [Fact]
    public void Translate_GroupByComma_Unions()
    {
        var nodes = Load().DocumentNode.SelectNodes(Translate("h1, a.detail"));

        Assert.Equal(3, nodes!.Count);
    }

    /// <summary>
    /// 不支持的选择器必须报错并说明原因，不能返回一条看着像 XPath 的垃圾表达式.
    /// </summary>
    /// <param name="selector">不支持的写法.</param>
    [Theory]
    [InlineData("div:has(a)")]
    [InlineData("div[")]
    [InlineData("div:contains(文字)")]
    [InlineData("li:nth-child(2n+1)")]
    [InlineData("a, , b")]
    [InlineData("> div")]
    public void Translate_Unsupported_ReturnsError(string selector)
    {
        var ok = CssSelectorTranslator.TryTranslate(selector, out var xpath, out var error);

        Assert.False(ok);
        Assert.True(string.IsNullOrEmpty(xpath));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>
    /// 首尾空白是复制粘贴的正常结果，不该报错.
    /// </summary>
    [Fact]
    public void Translate_LeadingWhitespace_IsAccepted()
    {
        var ok = CssSelectorTranslator.TryTranslate("  .title  ", out var xpath, out var error);

        Assert.True(ok, error);
        Assert.Single(Load().DocumentNode.SelectNodes(xpath)!);
    }

    /// <summary>
    /// 空选择器要明确报错（配置里写了 name 忘写选择器时最常见）.
    /// </summary>
    [Fact]
    public void Translate_Empty_ReturnsError()
    {
        Assert.False(CssSelectorTranslator.TryTranslate("   ", out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>
    /// 属性值里含单引号时要用双引号包，不能拼出非法 XPath.
    /// </summary>
    [Fact]
    public void Translate_ValueWithSingleQuote_StillSelects()
    {
        var document = new HtmlDocument();
        document.LoadHtml("<html><body><span data-note=\"a'b\">x</span></body></html>");

        var ok = CssSelectorTranslator.TryTranslate("span[data-note=\"a'b\"]", out var xpath, out var error);

        Assert.True(ok, error);
        var nodes = document.DocumentNode.SelectNodes(xpath);
        Assert.Single(nodes!);
    }

    private static string Translate(string selector)
    {
        var ok = CssSelectorTranslator.TryTranslate(selector, out var xpath, out var error);
        Assert.True(ok, $"{selector} 翻译失败：{error}");
        return xpath;
    }

    private static HtmlDocument Load()
    {
        var document = new HtmlDocument();
        document.LoadHtml(Page);
        return document;
    }
}
