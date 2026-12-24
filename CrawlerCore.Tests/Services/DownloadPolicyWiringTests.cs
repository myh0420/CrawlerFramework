// <copyright file="DownloadPolicyWiringTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
/// <c>includeRawData</c> / <c>enableCompression</c> 接线：以前只存在于审计表的 Ignored 里，
/// 真正决定行为的是 DI 时的 <c>DownloadsConfig</c> 与下载器里写死的 <c>Accept-Encoding</c>.
/// </summary>
public class DownloadPolicyWiringTests : IDisposable
{
    private readonly string blobRoot = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "crawler-dlpolicy", Guid.NewGuid().ToString("N"));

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
    /// 请求体没写这两个字段时必须能区分出来：默认 null，不是 false / true.
    /// </summary>
    /// <remarks>
    /// 这一点是整项的前提：把"没表态"当成 false，一次 <c>control/start</c> 就会顺手
    /// 关掉运维在 appsettings 里配好的原始字节保留。
    /// </remarks>
    [Fact]
    public void Json_MissingPolicy_StaysNull()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"seedUrls\":[\"http://a/1\"]}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(config);
        Assert.Null(config!.IncludeRawData);
        Assert.Null(config.EnableCompression);
    }

    /// <summary>
    /// 显式写进去的值要绑定成 bool 而不是被当成"没填".
    /// </summary>
    [Fact]
    public void Json_ExplicitValues_Bind()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            "{\"includeRawData\":true,\"enableCompression\":false}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(config);
        Assert.True(config!.IncludeRawData);
        Assert.False(config.EnableCompression);
    }

    /// <summary>
    /// 两个开关都要落到下载器上.
    /// </summary>
    [Fact]
    public void ApplyDownloadPolicy_SetsBothSwitches()
    {
        var downloader = this.CreateDownloader();

        downloader.ApplyDownloadPolicy(new RunDownloadPolicyOptions(IncludeRawData: true, EnableCompression: false));

        Assert.True(downloader.IncludeRawData);
        Assert.False(downloader.EnableCompression);
    }

    /// <summary>
    /// 上一轮开着，这一轮没表态：必须保持原值，不能因为"CLR 默认 false"被关掉.
    /// </summary>
    [Fact]
    public void ApplyDownloadPolicy_Unspecified_KeepsCurrentState()
    {
        var downloader = this.CreateDownloader();
        downloader.ApplyDownloadPolicy(new RunDownloadPolicyOptions(true, false));

        downloader.ApplyDownloadPolicy(new RunDownloadPolicyOptions(null, null));

        Assert.True(downloader.IncludeRawData);
        Assert.False(downloader.EnableCompression);
    }

    /// <summary>
    /// 关压缩必须发 <c>identity</c>：不发这个头的话，某些 CDN 仍会压缩，
    /// 而下载器是手动按 Content-Encoding 解压的，会直接解错.
    /// </summary>
    [Fact]
    public async Task CompressionOff_SendsIdentityInsteadOfGzip()
    {
        await using var server = new HeaderCaptureServer();
        var downloader = this.CreateDownloader();
        downloader.ApplyDownloadPolicy(new RunDownloadPolicyOptions(null, false));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        var header = Assert.Single(server.Requests);
        Assert.Contains("Accept-Encoding: identity", header, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("gzip", header, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 默认（或显式开启）仍要协商 gzip：这是带宽基线，不能被"关压缩"顺手改掉.
    /// </summary>
    [Fact]
    public async Task CompressionOn_SendsGzip()
    {
        await using var server = new HeaderCaptureServer();
        var downloader = this.CreateDownloader();
        downloader.ApplyDownloadPolicy(new RunDownloadPolicyOptions(null, true));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Contains("Accept-Encoding: gzip", Assert.Single(server.Requests), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 打开 includeRawData：原始字节要跟着结果回来；关掉则只留解码后的正文.
    /// </summary>
    /// <param name="includeRaw">是否保留原始字节.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RawData_FollowsPolicy(bool includeRaw)
    {
        await using var server = new HeaderCaptureServer();
        var downloader = this.CreateDownloader();
        downloader.ApplyDownloadPolicy(new RunDownloadPolicyOptions(includeRaw, null));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Contains("policy-body-marker", result.Content);
        Assert.Equal(includeRaw, result.RawData.Length > 0);
        if (includeRaw)
        {
            Assert.Equal(server.Body.Length, result.RawData.Length);
        }
    }

    /// <summary>
    /// 引擎拿到的是装饰器，两个开关必须穿过这层壳.
    /// </summary>
    [Fact]
    public void HeadlessFallbackDownloader_ForwardsDownloadPolicy()
    {
        var primary = this.CreateDownloader();
        var fallback = new RecordingDownloader();

        var shell = new CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader(
            primary,
            fallback,
            NullLogger<CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader>.Instance);

        shell.ApplyDownloadPolicy(new RunDownloadPolicyOptions(IncludeRawData: true, EnableCompression: false));

        Assert.True(primary.IncludeRawData);
        Assert.False(primary.EnableCompression);
        Assert.NotNull(fallback.LastOptions);
        Assert.True(fallback.LastOptions!.IncludeRawData);
        Assert.False(fallback.LastOptions.EnableCompression);
    }

    private AdvancedDownloader CreateDownloader()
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
            (ProxyManager?)null,
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));
    }

    /// <summary>
    /// 只记录"收到了什么"，不发请求：用来验证装饰器转发.
    /// </summary>
    private sealed class RecordingDownloader : IDownloader, IDownloadPolicySink
    {
        public RunDownloadPolicyOptions? LastOptions { get; private set; }

        public int ConcurrentRequests { get; set; } = 1;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        public void ApplyDownloadPolicy(RunDownloadPolicyOptions options) => this.LastOptions = options;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task<DownloadResult> DownloadAsync(CrawlRequest request)
            => Task.FromResult(new DownloadResult { Url = request.Url, IsSuccess = false });

        public Task ShutdownAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// 最小 HTTP 服务：把请求头原样记下来，返回一段固定正文.
    /// </summary>
    private sealed class HeaderCaptureServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly List<string> requests = new();

        public HeaderCaptureServer()
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            this.acceptLoop = Task.Run(this.AcceptLoopAsync);
        }

        public int Port { get; }

        public string Url => $"http://127.0.0.1:{this.Port}/page";

        public byte[] Body { get; } = Encoding.UTF8.GetBytes(
            "<html><head><title>p</title></head><body><p>policy-body-marker</p>" +
            "这是一段足够长的静态正文，用来避免页面被判定为需要 JS 渲染的空壳。</body></html>");

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (this.requests)
                {
                    return this.requests.ToArray();
                }
            }
        }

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

                _ = Task.Run(() => this.HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var received = new StringBuilder();
                while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, this.cts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return;
                    }

                    received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                lock (this.requests)
                {
                    this.requests.Add(received.ToString());
                }

                var head = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n" +
                           $"Content-Length: {this.Body.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), this.cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(this.Body, this.cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(this.cts.Token).ConfigureAwait(false);
            }
        }
    }
}
