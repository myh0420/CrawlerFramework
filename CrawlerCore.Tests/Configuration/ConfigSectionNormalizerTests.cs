// <copyright file="ConfigSectionNormalizerTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 配置对象里"整节为 null"的处理：<see cref="ConfigSectionNormalizer"/> 补默认实例，
/// <see cref="ConfigValidator"/> 不再因此抛 NRE.
/// </summary>
/// <remarks>
/// <para>起因：配置属性都是"非可空 + 有默认值"，但 <c>System.Text.Json</c> 遇到请求体里显式的
/// <c>"proxy": null</c> 会把属性赋成 null（默认值不生效），随后 <c>ConfigValidator</c> 的
/// <c>crawlerConfig.Proxy.Enabled</c> 直接 NRE——<c>POST /api/config</c> 得到 <c>500</c>，
/// message 是 <c>Object reference not set to an instance of an object.</c>。</para>
/// <para>口径与 15.37 / 15.38 / 15.39 一致：显式 null = "未配置，用默认值"，补齐而不是报错；
/// 但补齐不能吞掉真正的错误（同一份输入里的越界值照样要报）。</para>
/// </remarks>
public sealed class ConfigSectionNormalizerTests
{
    /// <summary>
    /// 代理节为 null（就是当初 500 的那份输入）：补齐、校验通过、默认值在场.
    /// </summary>
    [Fact]
    public void ProxyNull_IsFilled_AndValidateSucceeds()
    {
        var config = new AppCrawlerConfig();
        config.CrawlerConfig.Proxy = null!;

        var filled = ConfigSectionNormalizer.FillMissingSections(config);

        Assert.Contains("crawlerConfig.proxy", filled);
        Assert.NotNull(config.CrawlerConfig.Proxy);
        Assert.False(config.CrawlerConfig.Proxy.Enabled);
        Assert.Equal(30, config.CrawlerConfig.Proxy.TestIntervalMinutes);

        var result = new ConfigValidator().Validate(config);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Object reference", StringComparison.Ordinal));
    }

    /// <summary>
    /// 根下三个节全为 null：三个都补上，且下层各节也齐.
    /// </summary>
    [Fact]
    public void RootSectionsNull_AreAllFilled()
    {
        var config = new AppCrawlerConfig
        {
            CrawlerConfig = null!,
            Logging = null!,
            ConfigCenter = null!,
        };

        var filled = ConfigSectionNormalizer.FillMissingSections(config);

        Assert.Contains("crawlerConfig", filled);
        Assert.Contains("logging", filled);
        Assert.Contains("configCenter", filled);
        Assert.NotNull(config.CrawlerConfig.Basic);
        Assert.NotNull(config.CrawlerConfig.Storage);
        Assert.NotNull(config.Logging.LogLevel);
        Assert.NotNull(config.ConfigCenter.Consul);
    }

    /// <summary>
    /// 深处的节为 null（重试策略、退避、blob 回收、索引保留、raw 清理、日志级别、Consul）：逐条点名.
    /// </summary>
    [Fact]
    public void NestedSectionsNull_AreFilledWithPaths()
    {
        var config = new AppCrawlerConfig();
        config.CrawlerConfig.AntiBot.RetryPolicy = null!;
        config.CrawlerConfig.AntiBot.BlockBackoff = null!;
        config.CrawlerConfig.Storage.BlobGc = null!;
        config.CrawlerConfig.Storage.ApiIndexRetention = null!;
        config.CrawlerConfig.Storage.RawDataCleanup = null!;
        config.Logging.LogLevel = null!;
        config.ConfigCenter.Consul = null!;

        var filled = ConfigSectionNormalizer.FillMissingSections(config);

        Assert.Contains("crawlerConfig.antiBot.retryPolicy", filled);
        Assert.Contains("crawlerConfig.antiBot.blockBackoff", filled);
        Assert.Contains("crawlerConfig.storage.blobGc", filled);
        Assert.Contains("crawlerConfig.storage.apiIndexRetention", filled);
        Assert.Contains("crawlerConfig.storage.rawDataCleanup", filled);
        Assert.Contains("logging.logLevel", filled);
        Assert.Contains("configCenter.consul", filled);
        Assert.NotNull(config.CrawlerConfig.Storage.ApiIndexRetention);
    }

    /// <summary>
    /// 完整的配置：空操作，且不替换已有实例（引用不变）.
    /// </summary>
    [Fact]
    public void CompleteConfig_IsUntouched()
    {
        var config = new AppCrawlerConfig();
        var proxy = config.CrawlerConfig.Proxy;
        var storage = config.CrawlerConfig.Storage;

        var filled = ConfigSectionNormalizer.FillMissingSections(config);

        Assert.Empty(filled);
        Assert.Same(proxy, config.CrawlerConfig.Proxy);
        Assert.Same(storage, config.CrawlerConfig.Storage);
    }

    /// <summary>
    /// 幂等：补齐之后再调一次不会再有"补了什么".
    /// </summary>
    [Fact]
    public void FillMissingSections_IsIdempotent()
    {
        var config = new AppCrawlerConfig();
        config.CrawlerConfig.Proxy = null!;

        var first = ConfigSectionNormalizer.FillMissingSections(config);
        var second = ConfigSectionNormalizer.FillMissingSections(config);

        Assert.NotEmpty(first);
        Assert.Empty(second);
    }

    /// <summary>
    /// 传 null 不抛：调用方自己决定怎么报（HTTP 层已经改成 400 而不是 500）.
    /// </summary>
    [Fact]
    public void NullConfig_ReturnsEmptyWithoutThrowing()
    {
        Assert.Empty(ConfigSectionNormalizer.FillMissingSections(null));
    }

    /// <summary>
    /// 校验器自己也要扛住 null 配置，返回一条错误而不是 NRE.
    /// </summary>
    [Fact]
    public void Validate_WithNullConfig_ReturnsError()
    {
        var result = new ConfigValidator().Validate(null!);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("null", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 补齐不等于放水：同一份输入里的越界值仍然报错.
    /// </summary>
    [Fact]
    public void FillingDoesNotHideRealErrors()
    {
        var config = new AppCrawlerConfig();
        config.CrawlerConfig.Basic.MaxConcurrentTasks = 0;
        config.CrawlerConfig.Storage = null!;

        var result = new ConfigValidator().Validate(config);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("MaxConcurrentTasks", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("crawlerConfig.storage", StringComparison.Ordinal));
    }

    /// <summary>
    /// 从 JSON 复现那次 500：<c>"Proxy": null</c> 确实会把属性变成 null（默认值不生效），
    /// 然后校验器不再 NRE.
    /// </summary>
    [Fact]
    public void DeserializedNullSection_DoesNotThrow()
    {
        const string Json = """{ "CrawlerConfig": { "Proxy": null } }""";

        var config = System.Text.Json.JsonSerializer.Deserialize<AppCrawlerConfig>(Json);

        Assert.NotNull(config);
        Assert.Null(config!.CrawlerConfig.Proxy);   // 前提：反序列化确实把默认值顶掉了

        var result = new ConfigValidator().Validate(config);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.NotNull(config.CrawlerConfig.Proxy);
    }
}
