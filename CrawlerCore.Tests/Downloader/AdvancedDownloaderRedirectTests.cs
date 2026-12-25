using System.Net;
using System.Net.Sockets;
using System.Text;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Downloader;

/// <summary>
/// 重定向接线：请求体里的 <c>followRedirects</c> 以前没有任何消费点
/// （handler 上 <c>AllowAutoRedirect</c> 写死为 true），现在由下载器自己跟。
/// </summary>
public sealed class AdvancedDownloaderRedirectTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(
        Path.GetTempPath(), "crawler-redirect-tests", Guid.NewGuid().ToString("N"));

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

    [Fact]
    public async Task FollowRedirects_FollowsRelativeLocation_ToFinalPage()
    {
        await using var server = new RedirectServer(new Dictionary<string, RedirectStep>
        {
            ["/a"] = RedirectStep.Moved("/b"),
            ["/b"] = RedirectStep.Ok("final-page-body"),
        });
        var downloader = this.CreateDownloader();
        downloader.FollowRedirects = true;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/a") });

        Assert.True(result.IsSuccess);
        Assert.Contains("final-page-body", result.Content);
        Assert.Equal(200, result.StatusCode);

        // 相对 Location 必须按"当前这一跳"解析，而不是当成域名相对路径拼到奇怪的地方
        Assert.Equal(2, server.Requests.Count);
        Assert.StartsWith("GET /a", server.Requests[0]);
        Assert.StartsWith("GET /b", server.Requests[1]);

        // 落库的 URL 仍是请求时的地址：整条链共用一条记录，否则去重和断点续传都会错位
        Assert.Equal(server.Url("/a"), result.Url);

        // 第 80 项：落地地址单独给一份。解析层拿它当基准拼相对链接 ——
        // 以前这个值是算出来就丢，只进 trace，于是 /a 302 到 /b 之后的
        // href="detail.html" 仍按 /a 拼，指向不存在的地址且无任何日志
        Assert.Equal(server.Url("/b"), result.FinalUrl);
    }

    /// <summary>
    /// 没有重定向时 <see cref="DownloadResult.FinalUrl"/> 等于请求地址.
    /// </summary>
    /// <remarks>
    /// 消费方按 <c>string.IsNullOrEmpty(FinalUrl) ? Url : FinalUrl</c> 取基准，
    /// 无重定向的正常页也必须有值，否则会退化成"每条都要判空"。
    /// </remarks>
    [Fact]
    public async Task NoRedirect_FinalUrlEqualsRequestUrl()
    {
        await using var server = new RedirectServer(new Dictionary<string, RedirectStep>
        {
            ["/plain"] = RedirectStep.Ok("plain-body"),
        });
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/plain") });

        Assert.True(result.IsSuccess);
        Assert.Equal(server.Url("/plain"), result.Url);
        Assert.Equal(server.Url("/plain"), result.FinalUrl);
    }

    [Fact]
    public async Task FollowRedirects_Disabled_ReportsRedirectFailureWithoutFollowing()
    {
        await using var server = new RedirectServer(new Dictionary<string, RedirectStep>
        {
            ["/a"] = RedirectStep.Moved("/b"),
            ["/b"] = RedirectStep.Ok("should-not-be-fetched"),
        });
        var downloader = this.CreateDownloader();
        downloader.FollowRedirects = false;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/a") });

        // 不跟随就要"确定地失败"，把 Location 带出来；不能静默成功、也不能当普通失败重试
        Assert.False(result.IsSuccess);
        Assert.Equal("Redirect", result.ErrorType);
        Assert.Equal(301, result.StatusCode);
        Assert.Contains("/b", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task FollowRedirects_Loop_StopsAtFiveHops()
    {
        await using var server = new RedirectServer(new Dictionary<string, RedirectStep>
        {
            ["/loop"] = RedirectStep.Moved("/loop", 302),
        });
        var downloader = this.CreateDownloader();
        downloader.FollowRedirects = true;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/loop") });

        Assert.False(result.IsSuccess);
        Assert.Contains("重定向次数超过 5 次", result.ErrorMessage, StringComparison.Ordinal);

        // 首发 1 次 + 跟 5 跳，第 6 次之前就停手：跳数上限必须真拦在请求之前
        Assert.Equal(6, server.Requests.Count);
        Assert.All(server.Requests, r => Assert.StartsWith("GET /loop", r));
    }

    [Fact]
    public async Task FollowRedirects_PostBecomesGet_OnSeeOther()
    {
        await using var server = new RedirectServer(new Dictionary<string, RedirectStep>
        {
            ["/submit"] = RedirectStep.Moved("/done", 303),
            ["/done"] = RedirectStep.Ok("done-body"),
        });
        var downloader = this.CreateDownloader();
        downloader.FollowRedirects = true;

        var request = new CrawlRequest { Url = server.Url("/submit"), Method = CrawlMethod.POST };
        var result = await downloader.DownloadAsync(request);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, server.Requests.Count);
        Assert.StartsWith("POST /submit", server.Requests[0]);

        // 303 按规范必须换 GET；把 POST 重放到新地址是另一类副作用
        Assert.StartsWith("GET /done", server.Requests[1]);
    }

    [Fact]
    public async Task FollowRedirects_RejectsNonHttpScheme()
    {
        await using var server = new RedirectServer(new Dictionary<string, RedirectStep>
        {
            ["/file"] = RedirectStep.Moved("file:///etc/passwd", 302),
        });
        var downloader = this.CreateDownloader();
        downloader.FollowRedirects = true;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/file") });

        // 3xx 指向 file:// 时链路立刻断掉：跟进去等于把本地文件读成"抓取结果"
        Assert.False(result.IsSuccess);
        Assert.Contains("协议不被允许", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("https://example.com/a", "http://example.com/b", true)]
    [InlineData("https://example.com/a", "https://example.com/b", false)]
    [InlineData("http://example.com/a", "https://example.com/b", false)]
    [InlineData("http://example.com/a", "http://example.com/b", false)]
    [InlineData("not-a-url", "http://example.com/b", false)]
    public void IsHttpsToHttpDowngrade_OnlyFlagsHttpsToHttp(
        string fromUrl, string toUrl, bool expected)
    {
        Assert.Equal(expected, AdvancedDownloader.IsHttpsToHttpDowngrade(fromUrl, toUrl));
    }

    private AdvancedDownloader CreateDownloader()
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 2,
        };

        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 2),
            new RotatingUserAgentService(null),
            new ProxyManager(null),
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 2));

        config.RetryPolicy.MaxRetries = 0;
        downloader.Timeout = TimeSpan.FromSeconds(10);
        return downloader;
    }

    /// <summary>
    /// 一跳的剧本：要么 3xx + Location，要么 200 + 正文.
    /// </summary>
    private sealed record RedirectStep(int Status, string? Location, string Body)
    {
        public static RedirectStep Moved(string location, int status = 301) => new(status, location, string.Empty);

        public static RedirectStep Ok(string body) => new(200, null, body);
    }

    /// <summary>
    /// 可脚本化的最小 HTTP 服务：按路径返回 3xx 或 200，并记录每个请求行.
    /// </summary>
    private sealed class RedirectServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly Dictionary<string, RedirectStep> routes;
        private readonly List<string> requests = new();
        private readonly object requestLock = new();

        public RedirectServer(Dictionary<string, RedirectStep> routes)
        {
            this.routes = routes;
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            this.acceptLoop = Task.Run(this.AcceptLoopAsync);
        }

        public int Port { get; }

        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (this.requestLock)
                {
                    return this.requests.ToArray();
                }
            }
        }

        public string Url(string path) => $"http://127.0.0.1:{this.Port}{path}";

        public async ValueTask DisposeAsync()
        {
            await this.cts.CancelAsync();
            this.listener.Stop();
            try
            {
                await this.acceptLoop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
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
                    var header = await ReadHeadersAsync(stream);
                    if (string.IsNullOrEmpty(header))
                    {
                        return;
                    }

                    lock (this.requestLock)
                    {
                        this.requests.Add(header);
                    }

                    var requestLine = header.Split("\r\n")[0];
                    var path = requestLine.Split(' ')[1];
                    var step = this.routes.TryGetValue(path, out var found)
                        ? found
                        : RedirectStep.Ok("missing-route");

                    var response = new StringBuilder();
                    if (step.Location != null)
                    {
                        response.Append($"HTTP/1.1 {step.Status} Redirect\r\n");
                        response.Append($"Location: {step.Location}\r\n");
                        response.Append("Content-Length: 0\r\n");
                        response.Append("Connection: close\r\n\r\n");
                    }
                    else
                    {
                        var body = Encoding.UTF8.GetBytes(step.Body);
                        response.Append("HTTP/1.1 200 OK\r\n");
                        response.Append("Content-Type: text/html; charset=utf-8\r\n");
                        response.Append($"Content-Length: {body.Length}\r\n");
                        response.Append("Connection: close\r\n\r\n");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(response.ToString()));
                        await stream.WriteAsync(body);
                        await stream.FlushAsync();
                        return;
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response.ToString()));
                    await stream.FlushAsync();
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
            }
        }

        private static async Task<string> ReadHeadersAsync(NetworkStream stream)
        {
            var buffer = new byte[4096];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total));
                if (read == 0)
                {
                    break;
                }

                total += read;
                var text = Encoding.ASCII.GetString(buffer, 0, total);
                if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    return text;
                }
            }

            return total == 0 ? string.Empty : Encoding.ASCII.GetString(buffer, 0, total);
        }
    }
}
