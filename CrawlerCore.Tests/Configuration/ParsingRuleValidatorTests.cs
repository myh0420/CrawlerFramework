// <copyright file="ParsingRuleValidatorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 字段抽取规则的保存前校验测试.
/// </summary>
/// <remarks>
/// 这些用例守的是"错误尽量在保存时暴露"：规则写错若放到抓取时才失败，
/// 表现只是"这页这个字段永远是空的"，比 400 难查得多。
/// </remarks>
public class ParsingRuleValidatorTests
{
    /// <summary>
    /// 没配规则时不该报错（默认关闭、空数组是合法状态）.
    /// </summary>
    [Fact]
    public void Validate_NoRules_ReturnsNoErrors()
    {
        var errors = ParsingRuleValidator.Validate(new SelectorExtractionConfig());

        Assert.Empty(errors);
    }

    /// <summary>
    /// 整节为 null（老配置文件缺 Parsing）时也不能炸.
    /// </summary>
    [Fact]
    public void Validate_NullSection_ReturnsNoErrors()
    {
        Assert.Empty(ParsingRuleValidator.Validate(null));
    }

    /// <summary>
    /// 合法的 CSS + 字段名直接通过.
    /// </summary>
    [Fact]
    public void Validate_LegalCss_ReturnsNoErrors()
    {
        var config = WithRules(new SelectorFieldRule { Name = "title", Css = "h1.title" });

        Assert.Empty(ParsingRuleValidator.Validate(config));
    }

    /// <summary>
    /// 只有 XPath、没有 CSS 时也必须通过（CSS 是可选路径）.
    /// </summary>
    [Fact]
    public void Validate_XPathOnly_ReturnsNoErrors()
    {
        var config = WithRules(new SelectorFieldRule { Name = "price", XPath = "//span[@class='price']" });

        Assert.Empty(ParsingRuleValidator.Validate(config));
    }

    /// <summary>
    /// 翻译器不支持的 CSS 要当场拒掉，并指出是哪条规则.
    /// </summary>
    [Fact]
    public void Validate_UnsupportedCss_ReportsRuleName()
    {
        var config = WithRules(new SelectorFieldRule { Name = "price", Css = "div:has(> span)" });

        var errors = ParsingRuleValidator.Validate(config);

        var single = Assert.Single(errors);
        Assert.Contains("price", single, StringComparison.Ordinal);
        Assert.Contains("CSS", single, StringComparison.Ordinal);
    }

    /// <summary>
    /// 字段名为空要报错（否则取到的值没有键，等于白抓）.
    /// </summary>
    [Fact]
    public void Validate_EmptyName_ReportsError()
    {
        var config = WithRules(new SelectorFieldRule { Name = "  ", Css = "h1" });

        var errors = ParsingRuleValidator.Validate(config);

        Assert.Contains(errors, e => e.Contains("字段名不能为空", StringComparison.Ordinal));
    }

    /// <summary>
    /// 字段名重复要报错：同名会让后一条覆盖前一条，用户以为取了两份数据.
    /// </summary>
    [Fact]
    public void Validate_DuplicateName_ReportsError()
    {
        var config = WithRules(
            new SelectorFieldRule { Name = "title", Css = "h1" },
            new SelectorFieldRule { Name = "TITLE", Css = "h2" });

        var errors = ParsingRuleValidator.Validate(config);

        Assert.Contains(errors, e => e.Contains("字段名重复", StringComparison.Ordinal));
    }

    /// <summary>
    /// CSS 与 XPath 都为空的规则没有任何意义，要报错.
    /// </summary>
    [Fact]
    public void Validate_NoSelectorAtAll_ReportsError()
    {
        var config = WithRules(new SelectorFieldRule { Name = "title" });

        var errors = ParsingRuleValidator.Validate(config);

        Assert.Contains(errors, e => e.Contains("至少填一个", StringComparison.Ordinal));
    }

    /// <summary>
    /// 多条规则同时出错时要全部报出来，而不是只报第一条（反复试错很烦）.
    /// </summary>
    [Fact]
    public void Validate_MultipleBadRules_ReportsEachOnce()
    {
        var config = WithRules(
            new SelectorFieldRule { Name = string.Empty, Css = "h1" },
            new SelectorFieldRule { Name = "a", Css = "div:contains('x')" },
            new SelectorFieldRule { Name = "b" });

        var errors = ParsingRuleValidator.Validate(config);

        Assert.True(errors.Count >= 3, $"期望至少 3 条错误，实际 {errors.Count} 条：{string.Join(" / ", errors)}");
    }

    private static SelectorExtractionConfig WithRules(params SelectorFieldRule[] rules)
    {
        var config = new SelectorExtractionConfig { Enabled = true };
        config.Rules.AddRange(rules);
        return config;
    }
}
