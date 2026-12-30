// <copyright file="SelectorExtractionConfigProviderTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

/// <summary>
/// 字段抽取规则快照提供者的测试.
/// </summary>
/// <remarks>
/// 守的是"改完点保存即生效"这一节：以前 <c>IParser</c> 单例在首次解析时把规则钉死，
/// 页面上新加的规则同一进程里抓不到，要重启才生效（第 106 项实测踩到）。
/// </remarks>
public class SelectorExtractionConfigProviderTests
{
    /// <summary>
    /// 配置节完整时，各字段按字面读出来.
    /// </summary>
    [Fact]
    public void Read_FullSection_ReadsEveryField()
    {
        var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["crawlerConfig:Parsing:SelectorExtraction:Enabled"] = "true",
            ["crawlerConfig:Parsing:SelectorExtraction:Adaptive"] = "false",
            ["crawlerConfig:Parsing:SelectorExtraction:MinScore"] = "0.8",
            ["crawlerConfig:Parsing:SelectorExtraction:ValidateRescuedText"] = "false",
            ["crawlerConfig:Parsing:SelectorExtraction:FingerprintPath"] = "tmp/fp.json",
            ["crawlerConfig:Parsing:SelectorExtraction:MaxFingerprints"] = "42",
            ["crawlerConfig:Parsing:SelectorExtraction:Rules:0:Name"] = "title",
            ["crawlerConfig:Parsing:SelectorExtraction:Rules:0:Css"] = "h1.title",
            ["crawlerConfig:Parsing:SelectorExtraction:Rules:0:Multiple"] = "true",
        });

        var config = provider.Current;

        Assert.NotNull(config);
        Assert.True(config!.Enabled);
        Assert.False(config.Adaptive);
        Assert.Equal(0.8, config.MinScore);
        Assert.False(config.ValidateRescuedText);
        Assert.Equal("tmp/fp.json", config.FingerprintPath);
        Assert.Equal(42, config.MaxFingerprints);
        var rule = Assert.Single(config.Rules);
        Assert.Equal("title", rule.Name);
        Assert.Equal("h1.title", rule.Css);
        Assert.True(rule.Multiple);
    }

    /// <summary>
    /// 节点整个不存在时返回 null（而不是一个 enabled=false 的空配置）.
    /// </summary>
    [Fact]
    public void Read_MissingSection_ReturnsNull()
    {
        var provider = BuildProvider(new Dictionary<string, string?>());

        Assert.Null(provider.Current);
    }

    /// <summary>
    /// 只填 CSS、没有 XPath 的规则也必须保留（纯 CSS 规则以前被静默丢掉）.
    /// </summary>
    [Fact]
    public void Read_CssOnlyRule_IsKept()
    {
        var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["crawlerConfig:Parsing:SelectorExtraction:Enabled"] = "true",
            ["crawlerConfig:Parsing:SelectorExtraction:Rules:0:Name"] = "price",
            ["crawlerConfig:Parsing:SelectorExtraction:Rules:0:Css"] = "span.price",
        });

        var rule = Assert.Single(provider.Current!.Rules);
        Assert.Equal("span.price", rule.Css);
        Assert.Equal(string.Empty, rule.XPath);
    }

    /// <summary>
    /// 配置服务发变更时，快照要换成新对象（解析器靠引用判断要不要重建）.
    /// </summary>
    [Fact]
    public void ConfigChanged_ReplacesSnapshot()
    {
        var configService = new FakeConfigService();
        var provider = BuildProvider(new Dictionary<string, string?>(), configService);
        var before = provider.Current;

        configService.Raise(WithRules(("title", "h1.title")));
        var after = provider.Current;

        Assert.NotSame(before, after);
        Assert.Single(after!.Rules);
        Assert.True(after.Enabled);
    }

    /// <summary>
    /// 内容完全一样时不换引用：否则每次保存都会白重建一次提取器（还会白打日志）.
    /// </summary>
    [Fact]
    public void ConfigChanged_SameContent_KeepsReference()
    {
        var configService = new FakeConfigService();
        var provider = BuildProvider(new Dictionary<string, string?>(), configService);

        configService.Raise(WithRules(("title", "h1.title")));
        var first = provider.Current;

        configService.Raise(WithRules(("title", "h1.title")));
        var second = provider.Current;

        Assert.Same(first, second);
    }

    /// <summary>
    /// 克隆出来的快照必须独立：改源对象不能连带改了正在被解析器使用的快照.
    /// </summary>
    [Fact]
    public void Clone_IsIndependent()
    {        var source = WithRules(("title", "h1.title"));

        var clone = SelectorExtractionConfigProvider.Clone(source)!;

        Assert.NotSame(source, clone);
        Assert.NotSame(source.Rules, clone.Rules);
        Assert.NotSame(source.Rules[0], clone.Rules[0]);

        source.Rules[0].Css = "h2.changed";
        source.Rules.Add(new SelectorFieldRule { Name = "extra", Css = ".x" });

        Assert.Equal("h1.title", clone.Rules[0].Css);
        Assert.Single(clone.Rules);
    }

    /// <summary>
    /// 同一份规则的两条来源给出的"空"不是同一种空：IConfiguration 读出来是 ""，
    /// JSON 反序列化则是 null。不归一就会被判成"规则变了"，每次回看配置都白重建一次。
    /// </summary>
    [Fact]
    public void ConfigChanged_JsonStyleThenConfigurationStyle_KeepsReference()
    {
        var values = new Dictionary<string, string?>
        {
            [SelectorExtractionConfigProvider.SectionPath + ":Enabled"] = "true",
            [SelectorExtractionConfigProvider.SectionPath + ":Rules:0:Name"] = "title",
            [SelectorExtractionConfigProvider.SectionPath + ":Rules:0:Css"] = "h1.title",
        };

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var configService = new FakeConfigService();

        // 先走"保存接口"那条源：对象来自 JSON 反序列化，XPath/Attribute 是 null
        var provider = new SelectorExtractionConfigProvider(configuration, logger: null, configService);
        configService.Raise(new SelectorExtractionConfig
        {
            Enabled = true,
            Rules = { new SelectorFieldRule { Name = "title", Css = "h1.title", XPath = null, Attribute = null } },
        });
        var first = provider.Current;

        // 再走"文件变更"那条源：同一份规则，但 XPath 读出来是 ""
        configService.Raise(
            SelectorExtractionConfigProvider.Read(
                configuration.GetSection(SelectorExtractionConfigProvider.SectionPath))!);

        Assert.Same(first, provider.Current);
        Assert.Equal(string.Empty, provider.Current!.Rules[0].XPath);
        Assert.Equal(string.Empty, provider.Current.Rules[0].Attribute);
    }

    /// <summary>
    /// 边界：快照是只读的。原地改字段不会被发现（引用没变、也不会再比对），
    /// 所以拿到的实例不许改——这条用例把"约定"钉住，免得以后有人当它是可变对象。
    /// </summary>
    [Fact]
    public void Current_MutatedInPlace_IsNotDetected()
    {
        var configService = new FakeConfigService();
        var provider = BuildProvider(new Dictionary<string, string?>(), configService);

        configService.Raise(WithRules(("title", "h1.title")));
        var snapshot = provider.Current!;

        snapshot.Rules[0].Css = "h2.mutated";

        Assert.Same(snapshot, provider.Current);
        Assert.Equal("h2.mutated", provider.Current!.Rules[0].Css);
    }

    /// <summary>
    /// 空 Css 的两种写法（null 与 ""）不该被判成"规则变了".
    /// </summary>
    /// <remarks>
    /// 归一前这条会失败：IsEquivalent 用 string.Equals(Ordinal) 比，"" 与 null 不相等，
    /// 于是同一条规则会被当成新规则，白换引用、白重建抽取器。
    /// </remarks>
    [Fact]
    public void ConfigChanged_CssEmptyVersusNull_KeepsReference()
    {
        var configService = new FakeConfigService();
        var provider = BuildProvider(new Dictionary<string, string?>(), configService);

        configService.Raise(new SelectorExtractionConfig
        {
            Enabled = true,
            Rules = { new SelectorFieldRule { Name = "t", Css = null } },
        });
        var first = provider.Current;

        configService.Raise(new SelectorExtractionConfig
        {
            Enabled = true,
            Rules = { new SelectorFieldRule { Name = "t", Css = string.Empty } },
        });

        Assert.Same(first, provider.Current);
        Assert.Equal(string.Empty, provider.Current!.Rules[0].Css);
    }

    private static SelectorExtractionConfig WithRules(params (string Name, string Css)[] rules)
    {
        var config = new SelectorExtractionConfig { Enabled = true };
        foreach (var (name, css) in rules)
        {
            config.Rules.Add(new SelectorFieldRule { Name = name, Css = css });
        }

        return config;
    }

    private static SelectorExtractionConfigProvider BuildProvider(
        Dictionary<string, string?> values,
        IConfigService? configService = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        return new SelectorExtractionConfigProvider(configuration, logger: null, configService);
    }

    /// <summary>
    /// 只用来触发 ConfigChanged 的假配置服务.
    /// </summary>
    private sealed class FakeConfigService : IConfigService
    {
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

        public Task<AppCrawlerConfig> LoadConfigAsync(string? configPath = null) =>
            Task.FromResult(new AppCrawlerConfig());

        public AppCrawlerConfig GetCurrentConfig() => new ();

        public Task SaveConfigAsync(AppCrawlerConfig config, string? configPath = null) =>
            Task.CompletedTask;

        public void Raise(SelectorExtractionConfig extraction)
        {
            var next = new AppCrawlerConfig();
            next.CrawlerConfig.Parsing.SelectorExtraction = extraction;
            this.ConfigChanged?.Invoke(this, new ConfigChangedEventArgs { NewConfig = next, OldConfig = new AppCrawlerConfig() });
        }
    }
}
