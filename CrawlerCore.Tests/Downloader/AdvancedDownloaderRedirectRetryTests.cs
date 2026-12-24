using CrawlerFramework.CrawlerCore.Exceptions;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Downloader;

/// <summary>
/// 重定向链不成立时不能在下载器内部重试：同一个 302 循环再打一次还是循环.
/// </summary>
public sealed class AdvancedDownloaderRedirectRetryTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(
        Path.GetTempPath(), "crawler-redirect-retry", Guid.NewGuid().ToString("N"));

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
    /// 跳数超限必须一次就停：MaxRetries=2 时也只打首发 + 5 跳，不能 3×6 次.
    /// </summary>
    [Fact]
    public async Task RedirectLoop_ThrowsChainException_WithoutInnerRetries()
    {
        await using var server = new TinyLoopServer();
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal("Redirect", result.ErrorType);
        Assert.Contains("重定向次数超过 5 次", result.ErrorMessage, StringComparison.Ordinal);

        // 首发 1 + 5 跳 = 6；重试的话会是 18
        Assert.Equal(6, server.Hits);
    }

    /// <summary>
    /// 专用异常类型本身要能被识别（供引擎判"确定失败"）.
    /// </summary>
    [Fact]
    public void RedirectChainException_IsADownloadException()
    {
        var ex = new RedirectChainException("http://a/loop", "循环", 302);
        Assert.IsAssignableFrom<DownloadException>(ex);
        Assert.Equal("http://a/loop", ex.Url);
        Assert.Equal(302, ex.StatusCode);
    }

    private AdvancedDownloader CreateDownloader()
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 2,
        };

        // 刻意留 2 次重试：断言"链失败不重试"才有意义
        config.RetryPolicy.MaxRetries = 2;

        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 2),
            new RotatingUserAgentService(null),
            new ProxyManager(null),
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 2));

        downloader.Timeout = TimeSpan.FromSeconds(10);
        return downloader;
    }

    /// <summary>
    /// 永远 302 指向自己的最小服务，只数请求次数.
    /// </summary>
    private sealed class TinyLoopServer : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task loop;
        private int hits;

        public TinyLoopServer()
        {
            this.listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            this.listener.Start();
            this.Port = ((System.Net.IPEndPoint)this.listener.LocalEndpoint).Port;
            this.loop = Task.Run(this.AcceptAsync);
        }

        public int Port { get; }

        public int Hits => Volatile.Read(ref this.hits);

        public string Url => $"http://127.0.0.1:{this.Port}/loop";

        public async ValueTask DisposeAsync()
        {
            await this.cts.CancelAsync();
            this.listener.Stop();
            try
            {
                await this.loop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            this.cts.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!this.cts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try
                {
                    client = await this.listener.AcceptTcpClientAsync(this.cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            Interlocked.Increment(ref this.hits);
                            var stream = client.GetStream();
                            var buffer = new byte[4096];
                            await stream.ReadAsync(buffer);
                            var reply =
                                "HTTP/1.1 302 Found\r\n"
                                + "Location: /loop\r\n"
                                + "Content-Length: 0\r\n"
                                + "Connection: close\r\n\r\n";
                            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(reply));
                            await stream.FlushAsync();
                        }
                        catch (IOException)
                        {
                        }
                        catch (System.Net.Sockets.SocketException)
                        {
                        }
                    }
                });
            }
        }
    }
}
