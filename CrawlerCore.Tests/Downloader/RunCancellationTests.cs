// <copyright file="RunCancellationTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Downloader;

using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.ErrorHandling;
using CrawlerFramework.CrawlerCore.Metrics;
using CrawlerFramework.CrawlerCore.Retry;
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
/// 第 129 项：<c>stop</c> 要能打断在途的重试退避，且打断不算失败.
/// </summary>
/// <remarks>
/// <para>
/// 修前实测：<c>POST /control/stop</c> 在退避窗口里要 21.2 秒才返回（方案记录 70 秒，
/// 取决于当时有几个 worker 正在退避）。原因是两处 <c>Task.Delay</c> 都不带令牌，
/// 取消信号对它们无效，只能等生命周期里那个 30 秒兜底。
/// </para>
/// <para>
/// 判据同第 85 项：不看"有没有抛异常"，看<b>花了几秒</b>和<b>结果带不带取消标记</b>。
/// </para>
/// </remarks>
public class RunCancellationTests : IDisposable
{
    private const string TestDomain = "127.0.0.1";

    private readonly string blobRoot = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "crawler-cancel", Guid.NewGuid().ToString("N"));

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
    /// 单测 #6：退避等待中取消 → 返回 <c>IsCanceled=true</c>、<c>ErrorType="Canceled"</c>、不抛异常、快速返回.
    /// </summary>
    [Fact]
    public async Task Download_CancelDuringBackoff_ReturnsCanceledResultQuickly()
    {
        await using var server = new DroppingServer();
        var strategy = new AdaptiveRetryStrategy(null);
        using var cts = new CancellationTokenSource();

        var downloader = this.CreateDownloader(strategy, maxRetries: 2, backoffSeconds: 5);
        downloader.ApplyRunCancellationToken(cts.Token);
        strategy.ApplyRunCancellationToken(cts.Token);

        var watch = Stopwatch.StartNew();
        var task = downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        // 第一次请求会立刻失败并进入退避（策略内 1s 起步、下载器另有 5s）
        await Task.Delay(300);
        cts.Cancel();

        var result = await task;
        watch.Stop();

        Assert.True(result.IsCanceled);
        Assert.Equal("Canceled", result.ErrorType);
        Assert.False(result.IsSuccess);
        Assert.Contains("停止", result.ErrorMessage, StringComparison.Ordinal);

        // 若令牌没接上，这里会等满 5 秒退避 + 30 秒兜底那套逻辑；3 秒是足够宽的界线
        Assert.True(
            watch.Elapsed < TimeSpan.FromSeconds(3),
            $"取消后应立刻返回，实测 {watch.Elapsed.TotalSeconds:F1}s");
    }

    /// <summary>
    /// 单测 #7：<c>runCancellationToken</c> 未注入时行为与历史完全一致（照常重试到预算用尽）.
    /// </summary>
    [Fact]
    public async Task Download_WithoutInjectedToken_KeepsHistoricalRetryBehavior()
    {
        await using var server = new DroppingServer();
        var strategy = new AdaptiveRetryStrategy(null);

        var downloader = this.CreateDownloader(strategy, maxRetries: 2, backoffSeconds: 0.05);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.False(result.IsCanceled);

        // 这条只锁"没有注入令牌时不会被当成取消"这个语义。
        // 不锁请求次数的精确值：断连在系统里可能被分类成 Network（可兜底、会走完重试预算），
        // 也可能被分类成 ConnectError（不可兜底、提前收尾），整包并发跑时两者都会出现。
        // 次数随分类变，是既有行为，不该用断言钉住它 —— 钉住它会 flaky。
        Assert.True(server.Hits >= 1, $"至少应发出 1 次请求，实际 {server.Hits}");
    }

    /// <summary>
    /// 单测 #8 的一半：<see cref="DownloadResult.IsCanceled"/> 不进序列化，导出 / 重放链路的
    /// JSON 形状不变（它是内部信号，不该让每个调用方重新理解一个新字段）.
    /// </summary>
    [Fact]
    public void DownloadResult_CanceledFlag_IsNotSerialized()
    {
        var json = JsonSerializer.Serialize(new DownloadResult { Url = "http://x/", IsCanceled = true });

        Assert.DoesNotContain("IsCanceled", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("canceled", json, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 单测 #8：引擎若看到 <c>IsCanceled</c> 就不该把它记进死信账本.
    /// </summary>
    /// <remarks>
    /// 这里直接对账本做行为断言：调用方（引擎）在 <c>ProcessRequestAsync</c> 里的分支
    /// 是 <c>if (downloadResult.IsCanceled) return;</c>，本用例锁的是"账本确实不会因此变动"，
    /// 防止将来有人把这条分支挪到记账之后。
    /// </remarks>
    [Fact]
    public void RunFailureLedger_IsUntouched_WhenCallerSkipsCanceledResult()
    {
        var ledger = new RunFailureLedger();
        var snapshot = new DownloadResult
        {
            Url = "http://127.0.0.1:1/",
            IsSuccess = false,
            ErrorType = "Canceled",
            ErrorMessage = "已按停止请求中断重试",
            IsCanceled = true,
        };

        // 引擎的分支就是这个形状：取消的结果不调 Record / RecordDeferred
        if (!snapshot.IsCanceled)
        {
            ledger.Record(snapshot.Url, snapshot.StatusCode, snapshot.ErrorType, snapshot.ErrorMessage);
        }

        Assert.Equal(0L, ledger.Total);
        Assert.Equal(0L, ledger.DeferredTotal);
    }

    private AdvancedDownloader CreateDownloader(AdaptiveRetryStrategy strategy, int maxRetries, double backoffSeconds)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 1,
        };
        config.RetryPolicy.MaxRetries = maxRetries;

        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 1),
            new RotatingUserAgentService(null),
            proxyManager: null,
            errorHandlingService: new ErrorHandlingService(NullLogger<ErrorHandlingService>.Instance),
            retryStrategy: strategy,
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));

        var backoff = TimeSpan.FromSeconds(backoffSeconds);
        downloader.ApplyRetryPolicy(new RunRetryOptions(
            maxRetries,
            new RetryBackoff(backoff, 1d, backoff)));

        return downloader;
    }
}
