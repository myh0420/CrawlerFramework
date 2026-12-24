// <copyright file="RetryPolicyWiringTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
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
/// <c>retryPolicy</c> 接线：重试循环读的是 DI 那份 config，请求体的 maxRetries 以前进不来.
/// </summary>
public class RetryPolicyWiringTests : IDisposable
{
    private readonly string blobRoot = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "crawler-retrycfg", Guid.NewGuid().ToString("N"));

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
    /// 请求体没写 maxRetries 时必须能区分出来：null，而不是被默认 3 顶掉.
    /// </summary>
    /// <remarks>
    /// 组件模型的默认值 3 会让"没写"和"写 3"长得一模一样。若把没写当 3，
    /// appsettings 配成 5 次的部署会被一次 <c>control/start</c> 静默改成 3 次.
    /// </remarks>
    [Fact]
    public void Json_MissingMaxRetries_StaysNull()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"seedUrls\":[\"http://a/1\"]}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(config);
        Assert.Null(config!.RetryPolicy.MaxRetries);
    }

    /// <summary>
    /// 显式写 0 必须绑定成 0，不能退化成"没填".
    /// </summary>
    [Fact]
    public void Json_ExplicitZero_Binds()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"retryPolicy\":{\"maxRetries\":0}}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(config);
        Assert.Equal(0, config!.RetryPolicy.MaxRetries);
    }

    /// <summary>
    /// 三个取值要能分别落地：明确值、0、没表态（沿用）.
    /// </summary>
    [Fact]
    public void ApplyRetryPolicy_ThreeStates()
    {
        var downloader = this.CreateDownloader(maxRetriesInConfig: 5);

        downloader.ApplyRetryPolicy(new RunRetryOptions(1));
        Assert.Equal(1, downloader.RunMaxRetriesForTest);

        downloader.ApplyRetryPolicy(new RunRetryOptions(0));
        Assert.Equal(0, downloader.RunMaxRetriesForTest);

        downloader.ApplyRetryPolicy(new RunRetryOptions(null));
        Assert.Equal(0, downloader.RunMaxRetriesForTest);
    }

    /// <summary>
    /// 负数按 0 处理：循环写成 <c>retryCount &lt;= -1</c> 会一次都不打，
    /// 那不是"不重试"，那是"不请求".
    /// </summary>
    [Fact]
    public void ApplyRetryPolicy_Negative_ClampsToZero()
    {
        var downloader = this.CreateDownloader(maxRetriesInConfig: 3);

        downloader.ApplyRetryPolicy(new RunRetryOptions(-2));

        Assert.Equal(0, downloader.RunMaxRetriesForTest);
    }

    /// <summary>
    /// 引擎拿到的是装饰器，重试设置必须穿过这层壳.
    /// </summary>
    [Fact]
    public void HeadlessFallbackDownloader_ForwardsRetryPolicy()
    {
        var primary = this.CreateDownloader(maxRetriesInConfig: 3);
        var fallback = new RecordingDownloader();

        var shell = new CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader(
            primary,
            fallback,
            NullLogger<CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader>.Instance);

        shell.ApplyRetryPolicy(new RunRetryOptions(1));

        Assert.Equal(1, primary.RunMaxRetriesForTest);
        Assert.NotNull(fallback.LastOptions);
        Assert.Equal(1, fallback.LastOptions!.MaxRetries);
    }

    private AdvancedDownloader CreateDownloader(int maxRetriesInConfig)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 1,
        };
        config.RetryPolicy.MaxRetries = maxRetriesInConfig;

        return new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 1),
            new RotatingUserAgentService(null),
            (ProxyManager?)null,
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));
    }

    /// <summary>
    /// 只记录"收到了什么"，不发请求：用来验证装饰器转发.
    /// </summary>
    private sealed class RecordingDownloader : IDownloader, IRetryPolicySink
    {
        public RunRetryOptions? LastOptions { get; private set; }

        public int ConcurrentRequests { get; set; } = 1;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        public void ApplyRetryPolicy(RunRetryOptions options) => this.LastOptions = options;

        public System.Threading.Tasks.Task InitializeAsync() => System.Threading.Tasks.Task.CompletedTask;

        public System.Threading.Tasks.Task<DownloadResult> DownloadAsync(CrawlRequest request)
            => System.Threading.Tasks.Task.FromResult(new DownloadResult { Url = request.Url, IsSuccess = false });

        public System.Threading.Tasks.Task ShutdownAsync() => System.Threading.Tasks.Task.CompletedTask;
    }
}
