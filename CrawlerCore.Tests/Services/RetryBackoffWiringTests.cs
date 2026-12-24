// <copyright file="RetryBackoffWiringTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Text.Json;
using CrawlerFramework.CrawlerCore.ErrorHandling;
using CrawlerFramework.CrawlerCore.Exceptions;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 退避三参数接线：<c>RetryPolicy</c> 里的 1s / 2.0 / 5min 以前没有任何代码读过.
/// </summary>
public class RetryBackoffWiringTests
{
    /// <summary>
    /// 不表态时必须与历史实现逐字一致：默认分支 3 秒基数 × 1.5^n.
    /// </summary>
    /// <remarks>
    /// 这条是本次改动最关键的护栏：接参数最容易顺手把默认值也换了，
    /// 那会让所有没表态的部署升级后退避节奏变慢，而没人会想到是"接线"导致的.
    /// 用裸 <see cref="Exception"/> 是刻意的 —— 它落到 <c>ErrorType.Other</c>，
    /// 走的就是那段 <c>_ =&gt; 3s</c> 的默认基数，不受具体异常映射影响.
    /// </remarks>
    /// <param name="retryCount">重试次数.</param>
    /// <param name="expectedSeconds">期望秒数.</param>
    [Theory]
    [InlineData(0, 3.0)]
    [InlineData(1, 4.5)]
    [InlineData(2, 6.75)]
    [InlineData(3, 10.125)]
    public void NullBackoff_KeepsHistoricalTiming(int retryCount, double expectedSeconds)
    {
        var service = new ErrorHandlingService(NullLogger<ErrorHandlingService>.Instance);
        var ex = new Exception("boom");

        var delay = service.GetRecommendedDelay(ex, retryCount);

        Assert.Equal(expectedSeconds, delay.TotalSeconds, 3);
    }

    /// <summary>
    /// 不表态时"按错误类型取基数"这一条也必须还在：下载异常（500）映射到网络错误，基数是 2 秒.
    /// </summary>
    /// <remarks>
    /// 显式写 <c>initialDelay</c> 会把这个差异化基数压平（统一成一个数），
    /// 所以这条单独钉住"没写就还分类型".
    /// </remarks>
    [Fact]
    public void NullBackoff_StillVariesBaseByErrorType()
    {
        var service = new ErrorHandlingService(NullLogger<ErrorHandlingService>.Instance);
        var network = new DownloadException("http://test/1", "boom", 500);

        Assert.Equal(2.0, service.GetRecommendedDelay(network, 0).TotalSeconds, 3);
        Assert.Equal(3.0, service.GetRecommendedDelay(new Exception("boom"), 0).TotalSeconds, 3);
    }

    /// <summary>
    /// 显式给基数与乘数时按给定值算，不再按错误类型取基数.
    /// </summary>
    [Fact]
    public void ExplicitInitialDelayAndMultiplier_AreUsed()
    {
        var service = new ErrorHandlingService(NullLogger<ErrorHandlingService>.Instance);
        var ex = new DownloadException("http://test/1", "boom", 500);
        var backoff = new RetryBackoff(TimeSpan.FromSeconds(1), 2d);

        Assert.Equal(1.0, service.GetRecommendedDelay(ex, 0, backoff).TotalSeconds, 3);
        Assert.Equal(2.0, service.GetRecommendedDelay(ex, 1, backoff).TotalSeconds, 3);
        Assert.Equal(4.0, service.GetRecommendedDelay(ex, 2, backoff).TotalSeconds, 3);
    }

    /// <summary>
    /// 上限必须生效：不封顶的话乘数一放大就会等到天荒地老.
    /// </summary>
    [Fact]
    public void MaxDelay_CapsTheWait()
    {
        var service = new ErrorHandlingService(NullLogger<ErrorHandlingService>.Instance);
        var ex = new DownloadException("http://test/1", "boom", 500);
        var backoff = new RetryBackoff(TimeSpan.FromSeconds(1), 2d, TimeSpan.FromSeconds(5));

        Assert.Equal(5.0, service.GetRecommendedDelay(ex, 10, backoff).TotalSeconds, 3);
    }

    /// <summary>
    /// 乘数小于 1 会让"退避"变成"越重试越急"，按 1 处理.
    /// </summary>
    [Fact]
    public void MultiplierBelowOne_IsClampedToOne()
    {
        var service = new ErrorHandlingService(NullLogger<ErrorHandlingService>.Instance);
        var ex = new DownloadException("http://test/1", "boom", 500);
        var backoff = new RetryBackoff(TimeSpan.FromSeconds(2), 0.5d);

        Assert.Equal(2.0, service.GetRecommendedDelay(ex, 0, backoff).TotalSeconds, 3);
        Assert.Equal(2.0, service.GetRecommendedDelay(ex, 3, backoff).TotalSeconds, 3);
    }

    /// <summary>
    /// 请求体没写这三个字段时必须还是 null：组件初值 1s / 2.0 / 5min 若留着，
    /// "没表态"就会被顶成"写死"，反而把现有部署的退避改掉.
    /// </summary>
    [Fact]
    public void Json_MissingBackoffFields_StayNull()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"retryPolicy\":{\"maxRetries\":2}}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(config);
        Assert.Null(config!.RetryPolicy.InitialDelay);
        Assert.Null(config.RetryPolicy.BackoffMultiplier);
        Assert.Null(config.RetryPolicy.MaxDelay);
    }

    /// <summary>
    /// 显式写就要绑上，包括时长的字符串形式.
    /// </summary>
    [Fact]
    public void Json_ExplicitBackoffFields_Bind()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"retryPolicy\":{\"initialDelay\":\"00:00:01\",\"backoffMultiplier\":2.0,\"maxDelay\":\"00:00:30\"}}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(config);
        Assert.Equal(TimeSpan.FromSeconds(1), config!.RetryPolicy.InitialDelay);
        Assert.Equal(2.0, config.RetryPolicy.BackoffMultiplier);
        Assert.Equal(TimeSpan.FromSeconds(30), config.RetryPolicy.MaxDelay);
    }

    /// <summary>
    /// 下载器：请求体给了就落地，没给就回落到 DI 那份配置，两边都没有就是 null.
    /// </summary>
    [Fact]
    public void Downloader_ResolvesBackoffFromRequestThenConfig()
    {
        var config = new AdvancedCrawlConfiguration { RespectRobotsTxt = false };
        config.RetryPolicy.InitialDelay = TimeSpan.FromSeconds(7);
        var downloader = CreateDownloader(config);

        // 请求体给了乘数，基数没给 → 基数回落到配置的 7 秒
        downloader.ApplyRetryPolicy(new RunRetryOptions(null, new RetryBackoff(null, 1.5d)));
        Assert.NotNull(downloader.RunBackoffForTest);
        Assert.Equal(TimeSpan.FromSeconds(7), downloader.RunBackoffForTest!.InitialDelay);
        Assert.Equal(1.5d, downloader.RunBackoffForTest.Multiplier);

        // 请求体只给 maxRetries，退避全空 → 仍回落到配置
        downloader.ApplyRetryPolicy(new RunRetryOptions(1));
        Assert.Equal(TimeSpan.FromSeconds(7), downloader.RunBackoffForTest!.InitialDelay);
    }

    /// <summary>
    /// 两边都没表态时必须是 null —— 只有 null 才会走历史实现.
    /// </summary>
    [Fact]
    public void Downloader_NoBackoffAnywhere_LeavesNull()
    {
        var downloader = CreateDownloader(new AdvancedCrawlConfiguration { RespectRobotsTxt = false });

        downloader.ApplyRetryPolicy(new RunRetryOptions(0, RetryBackoff.Default));

        Assert.Null(downloader.RunBackoffForTest);
    }

    /// <summary>
    /// 引擎拿到的是装饰器，退避参数也必须穿过这层壳.
    /// </summary>
    [Fact]
    public void HeadlessFallbackDownloader_ForwardsBackoff()
    {
        var primary = CreateDownloader(new AdvancedCrawlConfiguration { RespectRobotsTxt = false });
        var fallback = new RecordingDownloader();

        var shell = new CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader(
            primary,
            fallback,
            NullLogger<CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader>.Instance);

        shell.ApplyRetryPolicy(new RunRetryOptions(3, new RetryBackoff(TimeSpan.FromSeconds(2), 3d, TimeSpan.FromSeconds(9))));

        Assert.NotNull(fallback.LastOptions);
        Assert.Equal(TimeSpan.FromSeconds(2), fallback.LastOptions!.Backoff!.InitialDelay);
        Assert.Equal(3d, fallback.LastOptions.Backoff.Multiplier);
        Assert.Equal(TimeSpan.FromSeconds(9), fallback.LastOptions.Backoff.MaxDelay);
    }

    private static AdvancedDownloader CreateDownloader(AdvancedCrawlConfiguration config)
    {
        return new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 1),
            new RotatingUserAgentService(null),
            (ProxyManager?)null,
            blobStore: new ContentBlobStore(System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "crawler-backoff", Guid.NewGuid().ToString("N"))),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));
    }

    /// <summary>
    /// 只记录参数，不发请求.
    /// </summary>
    private sealed class RecordingDownloader : IDownloader, IRetryPolicySink
    {
        public RunRetryOptions? LastOptions { get; private set; }

        public int ConcurrentRequests { get; set; } = 1;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        public void ApplyRetryPolicy(RunRetryOptions options) => this.LastOptions = options;

        public System.Threading.Tasks.Task InitializeAsync() => System.Threading.Tasks.Task.CompletedTask;

        public System.Threading.Tasks.Task<CrawlerFramework.CrawlerEntity.Models.DownloadResult> DownloadAsync(
            CrawlerFramework.CrawlerEntity.Models.CrawlRequest request)
            => System.Threading.Tasks.Task.FromResult(
                new CrawlerFramework.CrawlerEntity.Models.DownloadResult { Url = request.Url, IsSuccess = false });

        public System.Threading.Tasks.Task ShutdownAsync() => System.Threading.Tasks.Task.CompletedTask;
    }
}
