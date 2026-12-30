// <copyright file="ElementFingerprintMatcherTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Extractor;

using CrawlerFramework.CrawlerCore.Extractors;
using CrawlerFramework.CrawlerEntity.Models;
using HtmlAgilityPack;
using Xunit;

/// <summary>
/// 自愈命中可信度：只比"有没有文本 / 数字对不对得上 / 长度量级"，
/// 结构像但内容不像时必须判不可信，宁可当没取到，也不产出错值.
/// </summary>
public sealed class ElementFingerprintMatcherTests
{
    /// <summary>
    /// 历史指纹没存文本（早期版本）时必须放行，不能把老指纹全判死.
    /// </summary>
    [Fact]
    public void IsTextPlausible_NoExpectedText_Allows()
    {
        var fingerprint = new SelectorFingerprint { Tag = "div", TextPrefix = string.Empty };
        var node = Load("<div class=\"price\">价格区</div>");

        Assert.True(ElementFingerprintMatcher.IsTextPlausible(fingerprint, node, out var reason));
        Assert.Equal(string.Empty, reason);
    }

    /// <summary>
    /// 候选节点是空壳：即便结构一模一样也不能当命中.
    /// </summary>
    [Fact]
    public void IsTextPlausible_EmptyCandidate_Rejects()
    {
        var fingerprint = new SelectorFingerprint { Tag = "div", TextPrefix = "¥99" };
        var node = Load("<div class=\"price\">   </div>");

        Assert.False(ElementFingerprintMatcher.IsTextPlausible(fingerprint, node, out var reason));
        Assert.Equal("候选节点没有文本", reason);
    }

    /// <summary>
    /// 历史样本带数字、候选一个数字都没有：典型"救到旁边的说明文字".
    /// </summary>
    [Fact]
    public void IsTextPlausible_DigitsLost_Rejects()
    {
        var fingerprint = new SelectorFingerprint { Tag = "div", TextPrefix = "¥99.00 元" };
        var node = Load("<div class=\"label\">价格区</div>");

        Assert.False(ElementFingerprintMatcher.IsTextPlausible(fingerprint, node, out var reason));
        Assert.Contains("数字", reason, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// 文本长度差 4 倍以上（放大或缩小）都不能信.
    /// </summary>
    /// <param name="actualText">候选文本.</param>
    [Theory]
    [InlineData("1")]
    [InlineData("2026 年新款这一段是商品详情页里很长的营销文案，正常的价格节点不可能有这么多字，明显不是同一个元素")]
    public void IsTextPlausible_LengthOutOfRange_Rejects(string actualText)
    {
        var fingerprint = new SelectorFingerprint { Tag = "div", TextPrefix = "¥99.00" };
        var node = Load($"<div class=\"price\">{actualText}</div>");

        Assert.False(ElementFingerprintMatcher.IsTextPlausible(fingerprint, node, out var reason));
        Assert.Contains("文本长度", reason, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// 正常的价格变化（99 → 128）必须放行，否则每页都会被自己拦掉.
    /// </summary>
    [Fact]
    public void IsTextPlausible_SameShape_Allows()
    {
        var fingerprint = new SelectorFingerprint { Tag = "div", TextPrefix = "¥99" };
        var node = Load("<div class=\"price-v2\">¥128</div>");

        Assert.True(ElementFingerprintMatcher.IsTextPlausible(fingerprint, node, out var reason));
        Assert.Equal(string.Empty, reason);
    }

    private static HtmlNode Load(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        return document.DocumentNode.SelectSingleNode("//div");
    }
}
