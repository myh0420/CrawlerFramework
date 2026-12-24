// <copyright file="ProxyConfigWiringTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System.Collections.Generic;
using System.Text.Json;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// <c>proxySettings</c> 接线：以前只有下载器构造函数读（DI 启动那份 appsettings），
/// 请求体里的 enabled / proxyUrls / rotationStrategy 全部无效.
/// </summary>
public class ProxyConfigWiringTests : System.IDisposable
{
    private readonly string blobRoot = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "crawler-proxycfg", System.Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(this.blobRoot))
            {
                System.IO.Directory.Delete(this.blobRoot, recursive: true);
            }
        }
        catch (System.IO.IOException)
        {
        }
    }

    /// <summary>
    /// 请求体没写 enabled 时必须能区分出来：默认 null，不是 false.
    /// </summary>
    [Fact]
    public void ProxySettingsEnabled_IsNullWhenAbsent_FalseWhenExplicitlyOff()
    {
        var absent = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"seedUrls\":[\"http://a/1\"]}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var explicitOff = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"proxySettings\":{\"enabled\":false}}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(absent);
        Assert.Null(absent!.ProxySettings.Enabled);
        Assert.False(explicitOff!.ProxySettings.Enabled);
    }

    /// <summary>
    /// enabled=true + 地址：打开代理、装载地址、按请求体换策略.
    /// </summary>
    [Fact]
    public void ApplyProxyConfig_Enabled_LoadsPoolAndStrategy()
    {
        var manager = new ProxyManager(null);
        var downloader = this.CreateDownloader(manager);

        var applied = downloader.ApplyProxyConfig(new RunProxyOptions(
            Enabled: true,
            ProxyUrls: ["http://127.0.0.1:9001", "http://127.0.0.1:9002"],
            Strategy: ProxyRotationStrategy.ByLatency));

        Assert.Equal(2, applied);
        Assert.True(downloader.UseProxies);
        Assert.Equal(2, manager.GetAllProxies().Count);
        Assert.Equal(ProxySelectionStrategy.ByLatency, manager.Strategy);
    }

    /// <summary>
    /// 上一轮开了代理，这一轮写 enabled=false 必须真的关掉.
    /// </summary>
    /// <remarks>
    /// 旧实现是 <c>enabled || this.useProxies</c>：开过就再也关不掉，日志里也不会说一句，
    /// 使用者只会看到"我关了它还在走代理"。
    /// </remarks>
    [Fact]
    public void ApplyProxyConfig_Disabled_TurnsProxiesOff()
    {
        var manager = new ProxyManager(null);
        var downloader = this.CreateDownloader(manager);

        downloader.ApplyProxyConfig(new RunProxyOptions(true, ["http://127.0.0.1:9001"], ProxyRotationStrategy.RoundRobin));
        Assert.True(downloader.UseProxies);

        var applied = downloader.ApplyProxyConfig(new RunProxyOptions(
            Enabled: false,
            ProxyUrls: [],
            Strategy: ProxyRotationStrategy.RoundRobin));

        Assert.False(downloader.UseProxies);
        Assert.False(manager.ProxyUsageEnabled);
        Assert.Equal(1, applied);
    }

    /// <summary>
    /// 没写 enabled（null）时一个字节都不改：控制台只发 seedUrls 不能把运维配好的代理关掉.
    /// </summary>
    [Fact]
    public void ApplyProxyConfig_Unspecified_KeepsCurrentState()
    {
        var manager = new ProxyManager(null);
        var downloader = this.CreateDownloader(manager);

        downloader.ApplyProxyConfig(new RunProxyOptions(
            true,
            ["http://127.0.0.1:9001"],
            ProxyRotationStrategy.Sticky));

        var applied = downloader.ApplyProxyConfig(new RunProxyOptions(
            Enabled: null,
            ProxyUrls: ["http://127.0.0.1:9999"],
            Strategy: ProxyRotationStrategy.Random));

        Assert.True(downloader.UseProxies);
        Assert.Equal(1, applied);
        Assert.Equal(ProxySelectionStrategy.Sticky, manager.Strategy);
        Assert.DoesNotContain(manager.GetAllProxies(), p => p.Address.Contains("9999", System.StringComparison.Ordinal));
    }

    /// <summary>
    /// 四个轮换策略逐一映射，不能靠强转（任一侧加值会静默落到 0 号值）.
    /// </summary>
    /// <param name="rotation">请求体策略.</param>
    /// <param name="expected">代理池策略.</param>
    [Theory]
    [InlineData(ProxyRotationStrategy.RoundRobin, ProxySelectionStrategy.RoundRobin)]
    [InlineData(ProxyRotationStrategy.Random, ProxySelectionStrategy.Random)]
    [InlineData(ProxyRotationStrategy.ByLatency, ProxySelectionStrategy.ByLatency)]
    [InlineData(ProxyRotationStrategy.Sticky, ProxySelectionStrategy.Sticky)]
    public void ApplyProxyConfig_MapsRotationStrategy(
        ProxyRotationStrategy rotation,
        ProxySelectionStrategy expected)
    {
        var manager = new ProxyManager(null);
        var downloader = this.CreateDownloader(manager);

        downloader.ApplyProxyConfig(new RunProxyOptions(true, ["http://127.0.0.1:9001"], rotation));

        Assert.Equal(expected, manager.Strategy);
    }

    /// <summary>
    /// 引擎拿到的是装饰器，代理设置必须穿过这层壳.
    /// </summary>
    [Fact]
    public void HeadlessFallbackDownloader_ForwardsProxyConfig()
    {
        var manager = new ProxyManager(null);
        var primary = this.CreateDownloader(manager);
        var fallback = new RecordingDownloader();

        var shell = new CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader(
            primary,
            fallback,
            NullLogger<CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader>.Instance);

        var applied = shell.ApplyProxyConfig(new RunProxyOptions(
            true,
            ["http://127.0.0.1:9001"],
            ProxyRotationStrategy.Random));

        Assert.Equal(1, applied);
        Assert.True(primary.UseProxies);
        Assert.Equal(ProxySelectionStrategy.Random, manager.Strategy);
        Assert.NotNull(fallback.LastOptions);
    }

    private AdvancedDownloader CreateDownloader(ProxyManager manager)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 1,
        };
        config.RetryPolicy.MaxRetries = 0;

        return new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 1),
            new RotatingUserAgentService(null),
            manager,
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));
    }

    /// <summary>
    /// 只记录"收到了什么"，不发请求：用来验证装饰器转发.
    /// </summary>
    private sealed class RecordingDownloader : CrawlerFramework.CrawlerInterFaces.Interfaces.IDownloader, IProxyConfigSink
    {
        public RunProxyOptions? LastOptions { get; private set; }

        public int ConcurrentRequests { get; set; } = 1;

        public System.TimeSpan Timeout { get; set; } = System.TimeSpan.FromSeconds(30);

        public int ApplyProxyConfig(RunProxyOptions options)
        {
            this.LastOptions = options;
            return options.ProxyUrls.Count;
        }

        public System.Threading.Tasks.Task InitializeAsync() => System.Threading.Tasks.Task.CompletedTask;

        public System.Threading.Tasks.Task<DownloadResult> DownloadAsync(CrawlRequest request)
            => System.Threading.Tasks.Task.FromResult(new DownloadResult { Url = request.Url, IsSuccess = false });

        public System.Threading.Tasks.Task ShutdownAsync() => System.Threading.Tasks.Task.CompletedTask;
    }
}
