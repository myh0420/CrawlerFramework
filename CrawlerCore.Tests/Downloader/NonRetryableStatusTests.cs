// <copyright file="NonRetryableStatusTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Downloader;

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
/// 第 85 项：不可重试的状态码必须在下载器内部就停手.
/// </summary>
/// <remarks>
/// <para>
/// 这批用例钉的是一个「判定写了、但那条路径走不到」的缺陷：4xx 是
/// <c>DownloadInternalAsync</c> 直接抛 <c>DownloadException</c> 出来的，而
/// <c>IsPermanentFailure</c> 的判定只写在「返回结果且 IsSuccess=false」的分支里。
/// 两者之间隔着一个 catch，于是 404 一路走到自适应重试策略，被重试两次、打三倍流量。
/// </para>
/// <para>
/// 所以这里的判据不是「返回值对不对」，而是「服务端到底被打了几次」——
/// 只有计数能证明它停手了。
/// </para>
/// </remarks>
public class NonRetryableStatusTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(
        Path.GetTempPath(), "crawler-nonretry", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.blobRoot))
            {
                Directory.Delete(this.blobRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// 默认判据（没表态 = 黑名单）下，404 只打一次.
    /// </summary>
    [Fact]
    public async Task Download_404_WithoutPolicy_HitsServerOnce()
    {
        await using var server = new FixedStatusServer(404);
        var downloader = this.CreateDownloader(maxRetries: 2);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(404, result.StatusCode);
        Assert.Equal(1, server.Hits);
    }

    /// <summary>
    /// 白名单 <c>["5xx"]</c> 下，403 也只打一次（403 在黑名单里是「可重试」）.
    /// </summary>
    /// <remarks>
    /// 这一条是白名单真正的价值：反爬常回 403，而换代理重试对某些站点有效、对另一些只是
    /// 继续撞墙。用户写 <c>["5xx"]</c> 就是在表态「403 别再试」。
    /// </remarks>
    [Fact]
    public async Task Download_403_WithWhitelist5xx_HitsServerOnce()
    {
        await using var server = new FixedStatusServer(403);
        var downloader = this.CreateDownloader(maxRetries: 2, retryableStatusCodes: ["5xx"]);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal(1, server.Hits);
    }

    /// <summary>
    /// 把 404 列进白名单就要真的重试：显式表态优先于内置黑名单.
    /// </summary>
    [Fact]
    public async Task Download_404_WithWhitelist404_StillRetries()
    {
        await using var server = new FixedStatusServer(404);
        var downloader = this.CreateDownloader(maxRetries: 2, retryableStatusCodes: ["404"]);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(404, result.StatusCode);
        Assert.Equal(3, server.Hits);
    }

    /// <summary>
    /// 5xx 始终可重试，白名单不影响它 —— 防「这次改动把所有失败都判成终态」.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("5xx")]
    public async Task Download_500_AlwaysRetries(string? whitelistItem)
    {
        await using var server = new FixedStatusServer(500);
        var whitelist = whitelistItem is null ? null : new[] { whitelistItem };
        var downloader = this.CreateDownloader(maxRetries: 2, retryableStatusCodes: whitelist);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(500, result.StatusCode);
        Assert.Equal(3, server.Hits);
    }

    private AdvancedDownloader CreateDownloader(int maxRetries, string[]? retryableStatusCodes = null)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 1,
        };
        config.RetryPolicy.MaxRetries = maxRetries;
        if (retryableStatusCodes is not null)
        {
            config.RetryPolicy.RetryableStatusCodes = retryableStatusCodes;
        }

        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 1),
            new RotatingUserAgentService(null),
            proxyManager: null,
            retryStrategy: new AdaptiveRetryStrategy(null, baseMaxRetries: 3),
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));

        // 退避压到毫秒级：用例要验的是「打了几次」，不是「等了多久」
        downloader.ApplyRetryPolicy(new RunRetryOptions(
            maxRetries,
            new RetryBackoff(TimeSpan.FromMilliseconds(10), 1d, TimeSpan.FromMilliseconds(20))));

        return downloader;
    }
}

/// <summary>
/// 固定状态码的最小 HTTP 服务，只做一件事：数被请求了几次.
/// </summary>
internal sealed class FixedStatusServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cts = new();
    private readonly int status;
    private readonly Task acceptLoop;
    private int hits;

    public FixedStatusServer(int status)
    {
        this.status = status;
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
            // 关停期的取消/套接字异常不影响结论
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

            _ = Task.Run(() => this.HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

                // 读完请求头（空行结束）就够：GET 没有正文
                while (true)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(line))
                    {
                        break;
                    }
                }

                Interlocked.Increment(ref this.hits);

                var body = Encoding.UTF8.GetBytes("<html><body><p>fixed status body</p></body></html>");

                // 用中性原因短语：某些 HttpHandler 会按原因短语做额外判断，写死 "Not Found" 反而引入变量
                var head = $"HTTP/1.1 {this.status} Fixed\r\n"
                    + "Content-Type: text/html; charset=utf-8\r\n"
                    + $"Content-Length: {body.Length}\r\n"
                    + "Connection: close\r\n\r\n";

                await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
                await stream.WriteAsync(body).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 客户端提前断开（超时、重试中的取消）不算测试失败
            }
        }
    }
}
