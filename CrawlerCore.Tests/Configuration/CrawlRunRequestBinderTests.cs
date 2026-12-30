// <copyright file="CrawlRunRequestBinderTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using System;
using System.Linq;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// <c>control/start</c> 请求体叠加：没写的字段必须沿用配置文件，不能退化成代码默认值.
/// </summary>
public class CrawlRunRequestBinderTests
{
    /// <summary>
    /// 本项的核心回归：配置里写 2 秒超时、请求体发 <c>{}</c>，以前跑出来是代码默认 30 秒.
    /// </summary>
    [Fact]
    public void EmptyObject_KeepsConfiguredTimeout()
    {
        var baseline = CreateBaseline();

        var binding = CrawlRunRequestBinder.Combine(baseline, "{}");

        Assert.Equal(2, binding.Config.TimeoutSeconds);
        Assert.Equal(7, binding.Config.MaxDepth);
        Assert.Empty(binding.AppliedKeys);
        Assert.Empty(binding.IgnoredKeys);
    }

    /// <summary>
    /// 完全没有请求体（或空串/字面量 null）时同样按配置跑.
    /// </summary>
    /// <param name="body">三种"等于没给"的请求体.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    public void MissingBody_KeepsBaseline(string? body)
    {
        var binding = CrawlRunRequestBinder.Combine(CreateBaseline(), body);

        Assert.Equal(2, binding.Config.TimeoutSeconds);
        Assert.Equal(10, binding.Config.MaxConcurrentTasks);
        Assert.Empty(binding.AppliedKeys);
    }

    /// <summary>
    /// 只给一个键时，其他键仍取配置值.
    /// </summary>
    [Fact]
    public void PartialBody_OnlyOverridesGivenKey()
    {
        var binding = CrawlRunRequestBinder.Combine(CreateBaseline(), "{\"timeoutSeconds\":5}");

        Assert.Equal(5, binding.Config.TimeoutSeconds);
        Assert.Equal(7, binding.Config.MaxDepth);
        Assert.Equal(10, binding.Config.MaxConcurrentTasks);
        Assert.Equal(new[] { "timeoutseconds" }, binding.AppliedKeys);
    }

    /// <summary>
    /// 键名大小写不敏感（调用方常按 .NET 属性名写）.
    /// </summary>
    [Fact]
    public void PascalCaseKey_MatchesCaseInsensitively()
    {
        var binding = CrawlRunRequestBinder.Combine(CreateBaseline(), "{\"TimeoutSeconds\":9}");

        Assert.Equal(9, binding.Config.TimeoutSeconds);
        Assert.Single(binding.AppliedKeys);
    }

    /// <summary>
    /// 请求体给了种子就用请求体的.
    /// </summary>
    [Fact]
    public void SeedUrls_FromBody_Wins()
    {
        var binding = CrawlRunRequestBinder.Combine(
            CreateBaseline(),
            "{\"seedUrls\":[\"http://127.0.0.1:1/a\"]}");

        Assert.Equal(new[] { "http://127.0.0.1:1/a" }, binding.Config.SeedUrls);
    }

    /// <summary>
    /// 请求体显式给空数组是"这一轮不抓"，不能被配置文件的种子补回来。
    /// </summary>
    [Fact]
    public void ExplicitEmptySeeds_DoNotFallBackToConfig()
    {
        var binding = CrawlRunRequestBinder.Combine(CreateBaseline(), "{\"seedUrls\":[]}");

        Assert.Empty(binding.Config.SeedUrls);
    }

    /// <summary>
    /// 嵌套对象逐键合并：只写 retryPolicy.maxRetries 时，配置里的退避节奏不能被清成默认值.
    /// </summary>
    [Fact]
    public void NestedObject_MergesInsteadOfReplacing()
    {
        var baseline = CreateBaseline();
        baseline.RetryPolicy.MaxRetries = 5;
        baseline.RetryPolicy.InitialDelay = TimeSpan.FromSeconds(2);

        var binding = CrawlRunRequestBinder.Combine(baseline, "{\"retryPolicy\":{\"maxRetries\":1}}");

        Assert.Equal(1, binding.Config.RetryPolicy.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(2), binding.Config.RetryPolicy.InitialDelay);
        Assert.Equal(new[] { "retrypolicy.maxretries" }, binding.AppliedKeys);
    }

    /// <summary>
    /// 存储三个键写了也不生效（由 DI 与启动参数决定），必须回报而不是默默吃掉.
    /// </summary>
    [Fact]
    public void StorageKeys_AreReportedIgnored()
    {
        var baseline = CreateBaseline();

        var binding = CrawlRunRequestBinder.Combine(
            baseline,
            "{\"storageType\":\"Sqlite\",\"connectionString\":\"Data Source=x\",\"outputDirectory\":\"anywhere\"}");

        Assert.Equal(baseline.StorageType, binding.Config.StorageType);
        Assert.Equal(baseline.OutputDirectory, binding.Config.OutputDirectory);
        Assert.Empty(binding.AppliedKeys);
        Assert.Equal(new[] { "connectionstring", "outputdirectory", "storagetype" }, binding.IgnoredKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// 键名拼错时不能悄悄当成"没写"：要出现在 ignored 里，否则调用方会以为生效了.
    /// </summary>
    /// <remarks>
    /// 键名匹配是大小写不敏感的（与原来 <c>[FromBody]</c> 的绑定口径一致），
    /// 所以这里用真正不存在的键名，而不是只改大小写的写法.
    /// </remarks>
    [Fact]
    public void UnknownKey_IsReportedIgnored()
    {
        var binding = CrawlRunRequestBinder.Combine(CreateBaseline(), "{\"timeoutSecond\":1}");

        Assert.Equal(2, binding.Config.TimeoutSeconds);
        Assert.Empty(binding.AppliedKeys);
        Assert.Equal(new[] { "timeoutsecond" }, binding.IgnoredKeys);
    }

    /// <summary>
    /// 请求体不是合法 JSON：400 而不是按默认值闷头启动.
    /// </summary>
    [Fact]
    public void MalformedJson_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => CrawlRunRequestBinder.Combine(CreateBaseline(), "{\"timeoutSeconds\":"));

        Assert.Contains("JSON", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 请求体是数组/字符串这类非对象字面量：400.
    /// </summary>
    /// <param name="body">非对象字面量.</param>
    [Theory]
    [InlineData("[]")]
    [InlineData("\"abc\"")]
    [InlineData("123")]
    public void NonObjectJson_Throws(string body)
    {
        Assert.Throws<ArgumentException>(() => CrawlRunRequestBinder.Combine(CreateBaseline(), body));
    }

    /// <summary>
    /// 字段类型不对（字符串塞进 int）要报错，不能静默用默认值跑.
    /// </summary>
    [Fact]
    public void WrongValueType_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => CrawlRunRequestBinder.Combine(CreateBaseline(), "{\"timeoutSeconds\":\"abc\"}"));

        Assert.Contains("类型", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// 叠加不修改传进来的基线对象本身（同一次启动失败后重试不会带上脏值）.
    /// </summary>
    [Fact]
    public void OriginalBaseline_IsNotMutated()
    {
        var baseline = CreateBaseline();

        _ = CrawlRunRequestBinder.Combine(baseline, "{\"timeoutSeconds\":9,\"seedUrls\":[]}");

        Assert.Equal(2, baseline.TimeoutSeconds);
        Assert.Single(baseline.SeedUrls);
    }

    private static AdvancedCrawlConfiguration CreateBaseline() => new()
    {
        TimeoutSeconds = 2,
        MaxDepth = 7,
        MaxConcurrentTasks = 10,
        MaxPages = 500,
        RequestDelay = TimeSpan.FromMilliseconds(250),
        SeedUrls = ["http://127.0.0.1:1/seed"],
    };
}


