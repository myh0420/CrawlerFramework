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

    /// <summary>
    /// 请求体给了白名单就按它判；请求体没写过则用配置那份（默认空 = 黑名单）.
    /// </summary>
    /// <remarks>
    /// 三段回落要分开测：<c>null</c> 与「空数组」不是一回事 —— null 是「本轮没表态」，
    /// 沿用当前值（与 maxRetries 的既有语义一致）；空数组是「明确要求退回黑名单」。
    /// 若把 null 也当成清空，上一次 start 写的白名单会在下一轮被悄悄抹掉，而 appsettings 里
    /// 配的那份永远不会被发现「其实从没生效」.
    /// </remarks>
    [Fact]
    public void ApplyRetryPolicy_RetryableStatusCodes_ThreeStates()
    {
        // 从没被请求体覆盖过：用配置那份
        var fresh = this.CreateDownloader(maxRetriesInConfig: 3, retryableStatusCodesInConfig: ["403"]);
        fresh.ApplyRetryPolicy(new RunRetryOptions(3));
        Assert.Equal(["403"], fresh.RunRetryableStatusCodesForTest);

        var downloader = this.CreateDownloader(maxRetriesInConfig: 3, retryableStatusCodesInConfig: ["403"]);

        // 1. 请求体给了：用请求体
        downloader.ApplyRetryPolicy(new RunRetryOptions(3, null, ["429"]));
        Assert.Equal(["429"], downloader.RunRetryableStatusCodesForTest);

        // 2. 请求体没给（null）：沿用当前值，不回落、也不清空
        downloader.ApplyRetryPolicy(new RunRetryOptions(3));
        Assert.Equal(["429"], downloader.RunRetryableStatusCodesForTest);

        // 3. 请求体给空数组：明确表态「退回黑名单」
        downloader.ApplyRetryPolicy(new RunRetryOptions(3, null, []));
        Assert.Empty(downloader.RunRetryableStatusCodesForTest!);
    }

    /// <summary>
    /// 白名单也要穿过 headless 装饰器，否则兜底路径仍按黑名单判.
    /// </summary>
    [Fact]
    public void HeadlessFallbackDownloader_ForwardsRetryableStatusCodes()
    {
        var primary = this.CreateDownloader(maxRetriesInConfig: 3);
        var fallback = new RecordingDownloader();

        var shell = new CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader(
            primary,
            fallback,
            NullLogger<CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader>.Instance);

        shell.ApplyRetryPolicy(new RunRetryOptions(1, null, ["5xx"]));

        Assert.Equal(["5xx"], primary.RunRetryableStatusCodesForTest);
        Assert.Equal(["5xx"], fallback.LastOptions!.RetryableStatusCodes);
    }

    private AdvancedDownloader CreateDownloader(int maxRetriesInConfig, string[]? retryableStatusCodesInConfig = null)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 1,
        };
        config.RetryPolicy.MaxRetries = maxRetriesInConfig;
        if (retryableStatusCodesInConfig is { } codes)
        {
            config.RetryPolicy.RetryableStatusCodes = codes;
        }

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
