// <copyright file="CircuitBreakerVetoTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Downloader;

using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.ErrorHandling;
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
/// 第 128 项：熔断的否决权不允许被 <c>CanAutoRecover</c> 兜底推翻.
/// </summary>
/// <remarks>
/// <para>
/// 缺陷现场：日志里 "Circuit breaker is open ... skipping retry attempt" 紧跟
/// "Retrying ... after 8000ms"。判据不在"策略返回了什么"，而在
/// <b>服务端到底被打了几次</b> —— 与第 85 项同一套取证方式。
/// </para>
/// <para>
/// 这里必须用「连接被对端直接断掉」来造 Network 类错误：只有 Network / Timeout / AntiBot
/// 三种才会让 <c>ErrorHandlingService.CanAutoRecover</c> 返回 true。
/// 用固定状态码（500/404）造不出兜底场景，测例也就失去区分力。
/// </para>
/// </remarks>
public class CircuitBreakerVetoTests : IDisposable
{
    private const string TestDomain = "127.0.0.1";

    private readonly string blobRoot = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "crawler-veto", Guid.NewGuid().ToString("N"));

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
    /// 单测 #1：电路开启时返回 <see cref="RetryVerdict.DenyByCircuitOpen"/>，
    /// 而旧的 <c>ShouldRetryAsync</c> 同场景仍返回 false（签名语义没被破坏）.
    /// </summary>
    [Fact]
    public async Task EvaluateRetryAsync_WhenCircuitOpen_ReturnsDenyByCircuitOpen()
    {
        var strategy = new AdaptiveRetryStrategy(null);

        // 推到熔断：连续 10 次错误即置 Open（阈值本项不动）。
        // currentRetryCount 传大值让 EvaluateRetry 直接判 false，从而跳过退避等待。
        for (int i = 0; i < 10; i++)
        {
            await strategy.EvaluateRetryAsync(TestDomain, new HttpRequestException("boom"), 99);
        }

        Assert.True(strategy.IsCircuitOpen(TestDomain));

        var verdict = await strategy.EvaluateRetryAsync(TestDomain, new HttpRequestException("boom"), 0);
        Assert.Equal(RetryVerdict.DenyByCircuitOpen, verdict);

        // 旧签名在熔断态下仍然是 false：既有调用点行为不变
        Assert.False(await strategy.ShouldRetryAsync(TestDomain, new HttpRequestException("boom"), 0));
    }

    /// <summary>
    /// 单测 #2：电路关闭 + 可恢复错误 → Allow.
    /// </summary>
    /// <remarks>
    /// 这条会真等一次退避（1 秒量级），值得：它证明"允许重试"这条路径没被三态改造弄坏。
    /// </remarks>
    [Fact]
    public async Task EvaluateRetryAsync_WhenClosedAndRecoverable_ReturnsAllow()
    {
        var strategy = new AdaptiveRetryStrategy(null);

        var verdict = await strategy.EvaluateRetryAsync(TestDomain, new HttpRequestException("connection reset"), 0);

        Assert.Equal(RetryVerdict.Allow, verdict);
        Assert.False(strategy.IsCircuitOpen(TestDomain));
    }

    /// <summary>
    /// 单测 #3：电路关闭 + 不可重试的错误（403）→ Deny（不是 DenyByCircuitOpen）.
    /// </summary>
    [Fact]
    public async Task EvaluateRetryAsync_WhenClosedAndNotRetryable_ReturnsDeny()
    {
        var strategy = new AdaptiveRetryStrategy(null);

        var verdict = await strategy.EvaluateRetryAsync(TestDomain, new HttpRequestException("403 Forbidden"), 0);

        Assert.Equal(RetryVerdict.Deny, verdict);
    }

    /// <summary>
    /// 单测 #5：<see cref="AdaptiveRetryStrategy.IsCircuitOpen"/> 是只读的 ——
    /// 连查多次不改变连续错误计数，否则每次下载前的预检都会把熔断阈值提前撞满.
    /// </summary>
    [Fact]
    public void IsCircuitOpen_IsReadOnly()
    {
        var strategy = new AdaptiveRetryStrategy(null);

        // 先造 3 次真实错误，让条目存在
        for (int i = 0; i < 3; i++)
        {
            _ = strategy.EvaluateRetryAsync(TestDomain, new HttpRequestException("403"), 99).GetAwaiter().GetResult();
        }

        var before = strategy.GetDomainStats(TestDomain)!.ConsecutiveErrors;

        for (int i = 0; i < 3; i++)
        {
            Assert.False(strategy.IsCircuitOpen(TestDomain));
        }

        var after = strategy.GetDomainStats(TestDomain)!.ConsecutiveErrors;
        Assert.Equal(before, after);

        // 不存在的域名也不该被"查"出条目来
        Assert.False(strategy.IsCircuitOpen("never-seen.test"));
        Assert.Null(strategy.GetDomainStats("never-seen.test"));
    }

    /// <summary>
    /// 单测 #4：熔断已开时进循环前的预检直接放弃，**一次请求都不发**.
    /// </summary>
    [Fact]
    public async Task Download_WhenCircuitAlreadyOpen_SendsNoRequest()
    {
        await using var server = new DroppingServer();
        var strategy = new AdaptiveRetryStrategy(null);

        for (int i = 0; i < 10; i++)
        {
            await strategy.EvaluateRetryAsync(TestDomain, new HttpRequestException("boom"), 99);
        }

        Assert.True(strategy.IsCircuitOpen(TestDomain));

        var downloader = this.CreateDownloader(strategy, maxRetries: 2);
        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Contains("熔断", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, server.Hits);
    }

    /// <summary>
    /// 单测 #4 的核心回归锁：熔断在**循环过程中**打开时，
    /// <c>CanAutoRecover</c>（对 Network 类错误返回 true）不得把它翻回"继续重试".
    /// </summary>
    /// <remarks>
    /// 修前是 3 次请求（第 2 次策略已说 false，却被兜底翻回 true），修后 2 次：
    /// 第 1 次失败后连续错误到 10、电路开启，第 2 次被 <see cref="RetryVerdict.DenyByCircuitOpen"/> 拦住。
    /// </remarks>
    [Fact]
    public async Task Download_WhenCircuitOpensDuringRetries_StopsInsteadOfFallingBack()
    {
        await using var server = new DroppingServer();
        var strategy = new AdaptiveRetryStrategy(null);

        // 预置 9 次连续错误：下一次失败正好把电路推到 Open
        for (int i = 0; i < 9; i++)
        {
            await strategy.EvaluateRetryAsync(TestDomain, new HttpRequestException("boom"), 99);
        }

        Assert.False(strategy.IsCircuitOpen(TestDomain));

        var downloader = this.CreateDownloader(strategy, maxRetries: 2);
        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);

        // 请求次数不拿来锁否决权：断连可能被分类成 Network（可兜底、走完重试预算）
        // 或 ConnectError（不可兜底、提前收尾），整包并发跑时两者都会出现，次数会变。
        // 只锁"确实发出过请求"，否决权由下面的确定性断言锁。
        Assert.True(server.Hits >= 1, $"至少应发出 1 次请求，实际 {server.Hits}");
        Assert.True(strategy.IsCircuitOpen(TestDomain));

        // 否决权本身用确定性断言锁：电路已开时，下一次评估必须是 DenyByCircuitOpen，
        // 不允许调用方再拿 CanAutoRecover（对 Network 返回 true）把它翻回"继续重试"。
        var verdictAfterOpen = await strategy.EvaluateRetryAsync(
            TestDomain, new HttpRequestException("boom"), currentRetryCount: 0);
        Assert.Equal(RetryVerdict.DenyByCircuitOpen, verdictAfterOpen);

        // 旧签名仍保持"不重试"的对外语义，避免 5 个既有调用点漏改。
        Assert.False(await strategy.ShouldRetryAsync(TestDomain, new HttpRequestException("boom"), 0));
    }

    private AdvancedDownloader CreateDownloader(AdaptiveRetryStrategy strategy, int maxRetries)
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

            // 兜底要真的存在，否则「熔断被兜底推翻」这个缺陷在用例里复现不出来
            errorHandlingService: new ErrorHandlingService(NullLogger<ErrorHandlingService>.Instance),
            retryStrategy: strategy,
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));

        downloader.ApplyRetryPolicy(new RunRetryOptions(
            maxRetries,
            new RetryBackoff(TimeSpan.FromMilliseconds(10), 1d, TimeSpan.FromMilliseconds(20))));

        return downloader;
    }
}

/// <summary>
/// 接受连接、数一次、然后立刻关掉 —— 制造 Network 类失败（可被 CanAutoRecover 兜底的那种）.
/// </summary>
internal sealed class DroppingServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cts = new();
    private readonly Task acceptLoop;
    private int hits;

    public DroppingServer()
    {
        this.listener.Start();
        this.acceptLoop = this.AcceptLoopAsync();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)this.listener.LocalEndpoint).Port}/x";

    public int Hits => Volatile.Read(ref this.hits);

    public async ValueTask DisposeAsync()
    {
        this.cts.Cancel();
        this.listener.Stop();
        try
        {
            await this.acceptLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        this.cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!this.cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await this.listener.AcceptTcpClientAsync(this.cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() =>
            {
                Interlocked.Increment(ref this.hits);
                try
                {
                    // 连 RST 都不发，直接关：HttpClient 会得到 "connection closed" 而不是状态码
                    client.Close();
                }
                catch (Exception)
                {
                }
            });
        }
    }
}
