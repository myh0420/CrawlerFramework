// <copyright file="DedupPolicyResolverTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Dedup;

using CrawlerFramework.CrawlerCore.Dedup;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 站点级去重参数解析：命中顺序、子域匹配、字段继承与非法取值.
/// </summary>
public sealed class DedupPolicyResolverTests
{
    /// <summary>
    /// 没有站点规则时，一切走全局值.
    /// </summary>
    [Fact]
    public void NoRules_UsesGlobalSettings()
    {
        var resolver = new DedupPolicyResolver(new DataCleaningSettings
        {
            RemoveDuplicateContent = true,
            MinDuplicateChars = 300,
            DedupScope = "host",
        });

        var policy = resolver.Resolve("https://a.test/x");

        Assert.True(policy.Enabled);
        Assert.Equal(300, policy.MinChars);
        Assert.True(policy.GroupByHost);
        Assert.Null(policy.MatchedRule);
        Assert.Empty(resolver.Warnings);
    }

    /// <summary>
    /// 只覆盖阈值，其余字段继承全局；子域也命中.
    /// </summary>
    [Fact]
    public void HostRule_OverridesMinChars_AndMatchesSubdomains()
    {
        var resolver = new DedupPolicyResolver(new DataCleaningSettings
        {
            RemoveDuplicateContent = true,
            MinDuplicateChars = 256,
            DedupHostRules = [new DedupHostRule("example.com", null, 1024, null)],
        });

        var root = resolver.Resolve("https://example.com/a");
        var sub = resolver.Resolve("https://news.example.com/a");
        var other = resolver.Resolve("https://other.test/a");

        Assert.Equal(1024, root.MinChars);
        Assert.Equal("example.com", root.MatchedRule);
        Assert.Equal(1024, sub.MinChars);
        Assert.Equal(256, other.MinChars);
        Assert.Null(other.MatchedRule);

        // 只换阈值不该顺带改范围
        Assert.False(root.GroupByHost);
        Assert.True(root.Enabled);
    }

    /// <summary>
    /// 顺序优先：具体的站点规则写在通配规则前面才生效.
    /// </summary>
    [Fact]
    public void Rules_FirstMatchWins()
    {
        var resolver = new DedupPolicyResolver(new DataCleaningSettings
        {
            DedupHostRules =
            [
                new DedupHostRule("news.example.com", null, 4096, null),
                new DedupHostRule("*.example.com", null, 512, null),
            ],
        });

        Assert.Equal(4096, resolver.Resolve("https://news.example.com/a").MinChars);
        Assert.Equal(512, resolver.Resolve("https://blog.example.com/a").MinChars);

        // 通配写法同时覆盖根域，所以 example.com 命中的是第二条规则而不是"没命中"
        Assert.Equal("*.example.com", resolver.Resolve("https://example.com/a").MatchedRule);
        Assert.Null(resolver.Resolve("https://unlisted.test/a").MatchedRule);
    }

    /// <summary>
    /// 单站关掉去重：其余站点不受影响.
    /// </summary>
    [Fact]
    public void HostRule_CanDisableDedupForOneSite()
    {
        var resolver = new DedupPolicyResolver(new DataCleaningSettings
        {
            RemoveDuplicateContent = true,
            DedupHostRules = [new DedupHostRule("skip.test", false, null, null)],
        });

        Assert.False(resolver.Resolve("https://skip.test/a").Enabled);
        Assert.True(resolver.Resolve("https://keep.test/a").Enabled);
    }

    /// <summary>
    /// 只有该站点按站点分表，其它站点仍是全局表.
    /// </summary>
    [Fact]
    public void HostRule_CanSwitchScopePerSite()
    {
        var resolver = new DedupPolicyResolver(new DataCleaningSettings
        {
            DedupScope = "global",
            DedupHostRules = [new DedupHostRule("mirror.test", null, null, "host")],
        });

        Assert.True(resolver.Resolve("https://mirror.test/a").GroupByHost);
        Assert.False(resolver.Resolve("https://plain.test/a").GroupByHost);
    }

    /// <summary>
    /// 写错的范围不抛异常，但要留下警告并按 global 处理——悄悄吞掉会让用户以为配置生效了.
    /// </summary>
    [Fact]
    public void UnknownScope_WarnsAndFallsBackToGlobal()
    {
        var resolver = new DedupPolicyResolver(new DataCleaningSettings
        {
            DedupScope = "per-domain",
            DedupHostRules = [new DedupHostRule("a.test", null, null, "站点")],
        });

        var policy = resolver.Resolve("https://a.test/x");

        Assert.False(policy.GroupByHost);
        Assert.Equal(2, resolver.Warnings.Count);
    }

    /// <summary>
    /// 空站点、解析不出的 URL 都不能命中规则.
    /// </summary>
    [Fact]
    public void EmptyOrInvalidUrl_FallsBackToGlobal()
    {
        var resolver = new DedupPolicyResolver(new DataCleaningSettings
        {
            MinDuplicateChars = 128,
            DedupHostRules = [new DedupHostRule("", null, 1, null)],
        });

        Assert.Equal(128, resolver.Resolve(null).MinChars);
        Assert.Equal(128, resolver.Resolve("not a url").MinChars);
        Assert.Null(resolver.Resolve("not a url").MatchedRule);
    }

    /// <summary>
    /// 空设置按默认值处理，不抛异常（构造路径上不该有可炸的点）.
    /// </summary>
    [Fact]
    public void NullSettings_UsesDefaults()
    {
        var resolver = new DedupPolicyResolver(null);
        var policy = resolver.Resolve("https://a.test/x");

        Assert.True(policy.Enabled);
        Assert.Equal(256, policy.MinChars);
        Assert.False(policy.GroupByHost);
    }
}