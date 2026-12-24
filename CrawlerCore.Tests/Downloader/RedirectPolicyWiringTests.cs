using System.Net;
using System.Net.Sockets;
using System.Text;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Downloader;

/// <summary>
/// 重定向策略接线：跨主机跳转以前只看协议和 https→http 降级，换主机只写一条日志就继续发，
/// 于是 <c>allowedDomains</c> 拦得住"爬出站外的新链接"，拦不住"站内页 302 到站外"。
/// </summary>
public sealed class RedirectPolicyWiringTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(
        Path.GetTempPath(), "crawler-redirect-policy-tests", Guid.NewGuid().ToString("N"));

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

    [Theory]
    [InlineData("follow", true, CrossHostRedirectPolicy.Follow)]
    [InlineData("FOLLOW", true, CrossHostRedirectPolicy.Follow)]
    [InlineData("same-host", true, CrossHostRedirectPolicy.SameHost)]
    [InlineData("same_host", true, CrossHostRedirectPolicy.SameHost)]
    [InlineData("samehost", true, CrossHostRedirectPolicy.SameHost)]
    [InlineData("allow-list", true, CrossHostRedirectPolicy.AllowList)]
    [InlineData("allowlist", true, CrossHostRedirectPolicy.AllowList)]
    [InlineData("whitelist", true, CrossHostRedirectPolicy.AllowList)]
    [InlineData("  Same-Host  ", true, CrossHostRedirectPolicy.SameHost)]
    [InlineData(null, false, CrossHostRedirectPolicy.Follow)]
    [InlineData("   ", false, CrossHostRedirectPolicy.Follow)]
    [InlineData("samehostt", false, CrossHostRedirectPolicy.Follow)]
    public void TryParse_AcceptsKnownSpellings(
        string? raw, bool expectedOk, CrossHostRedirectPolicy expected)
    {
        Assert.Equal(expectedOk, CrossHostRedirectPolicies.TryParse(raw, out var policy));
        Assert.Equal(expected, policy);
    }

    [Theory]
    [InlineData("cdn.example.com", "*.example.com", true)]
    [InlineData("example.com", "*.example.com", true)]
    [InlineData("a.b.example.com", "*.example.com", true)]
    [InlineData("cdn.example.com", ".example.com", true)]
    [InlineData("cdn.example.com", "cdn.example.com", true)]
    [InlineData("cdn.example.com", "example.com", false)]
    [InlineData("evil-example.com", "*.example.com", false)]
    [InlineData("example.com.evil.io", "*.example.com", false)]
    [InlineData("cdn.example.com", "", false)]
    public void HostMatchesAny_RespectsLabelBoundary(string host, string pattern, bool expected)
    {
        Assert.Equal(expected, AdvancedDownloader.HostMatchesAny(host, [pattern]));
    }

    [Fact]
    public void HostMatchesAny_EmptyListMatchesNothing()
    {
        Assert.False(AdvancedDownloader.HostMatchesAny("cdn.example.com", null));
        Assert.False(AdvancedDownloader.HostMatchesAny("cdn.example.com", []));
    }

    [Fact]
    public void ApplyRedirectPolicy_NoStatement_KeepsHistoricalBehavior()
    {
        var (downloader, _) = this.CreateDownloader();

        downloader.ApplyRedirectPolicy(new RunRedirectOptions());

        // 不表态 = 完全照旧：跨主机照跟、跳数还是 5
        Assert.Equal(CrossHostRedirectPolicy.Follow, downloader.CrossHostPolicyForTest);
        Assert.Null(downloader.RunMaxRedirectsForTest);
        Assert.Equal(5, downloader.EffectiveMaxRedirects);
        Assert.Null(downloader.AllowedRedirectHostsForTest);
    }

    [Fact]
    public void ApplyRedirectPolicy_UnknownValue_StricterNotLooser()
    {
        var (downloader, _) = this.CreateDownloader();

        // 写错的值不能退回 follow：这个策略唯一的用途就是限制，静默退回等于用户以为上了锁
        downloader.ApplyRedirectPolicy(new RunRedirectOptions(CrossHostPolicy: "samehostt"));

        Assert.Equal(CrossHostRedirectPolicy.SameHost, downloader.CrossHostPolicyForTest);
    }

    [Fact]
    public void ApplyRedirectPolicy_MaxRedirectsBelowOne_ClampedToOne()
    {
        var (downloader, _) = this.CreateDownloader();

        downloader.ApplyRedirectPolicy(new RunRedirectOptions(MaxRedirects: 0));

        Assert.Equal(1, downloader.EffectiveMaxRedirects);
    }

    [Fact]
    public void ApplyRedirectPolicy_FallsBackToConfigWhenRequestSilent()
    {
        var (downloader, config) = this.CreateDownloader();
        config.RedirectPolicy.CrossHostRedirects = "allow-list";
        config.RedirectPolicy.AllowedRedirectHosts = ["*.cdn.example.com"];
        config.RedirectPolicy.MaxRedirects = 2;

        downloader.ApplyRedirectPolicy(new RunRedirectOptions());

        Assert.Equal(CrossHostRedirectPolicy.AllowList, downloader.CrossHostPolicyForTest);
        Assert.Equal(["*.cdn.example.com"], downloader.AllowedRedirectHostsForTest);
        Assert.Equal(2, downloader.EffectiveMaxRedirects);
    }

    [Fact]
    public async Task CrossHost_BlockedUnderSameHost_StopsBeforeSendingSecondRequest()
    {
        await using var server = new RedirectServer();
        server.Route("/cross", RedirectStep.Moved(server.UrlAs("127.0.0.2", "/ok")));
        server.Route("/ok", RedirectStep.Ok("<html><body>landed</body></html>"));

        var (downloader, _) = this.CreateDownloader();
        downloader.FollowRedirects = true;
        downloader.ApplyRedirectPolicy(new RunRedirectOptions(CrossHostPolicy: "same-host"));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/cross") });

        Assert.False(result.IsSuccess);

        // 必须是"确定失败"（带 ErrorType=Redirect），不能落进通用失败被重试三轮
        Assert.Equal("Redirect", result.ErrorType);
        Assert.Contains("拒绝跨主机重定向", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("127.0.0.2", result.ErrorMessage, StringComparison.Ordinal);

        // 判据是"根本没发第二个请求"：只拦在日志里不算拦
        Assert.Single(server.Requests);
        Assert.StartsWith("GET /cross", server.Requests[0]);
    }

    [Fact]
    public async Task CrossHost_FollowedByDefault_Guardrail()
    {
        await using var server = new RedirectServer();
        server.Route("/cross", RedirectStep.Moved(server.UrlAs("127.0.0.2", "/ok")));
        server.Route("/ok", RedirectStep.Ok("<html><body>landed</body></html>"));

        var (downloader, _) = this.CreateDownloader();
        downloader.FollowRedirects = true;
        downloader.ApplyRedirectPolicy(new RunRedirectOptions());

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/cross") });

        // 护栏组：没表态就跟以前一样跨主机照跟，否则"接上策略"会顺手打断 CDN 子域这类正常站点
        Assert.True(result.IsSuccess);
        Assert.Equal(2, server.Requests.Count);
        Assert.StartsWith("GET /ok", server.Requests[1]);
    }

    [Fact]
    public async Task CrossHost_AllowListPermitsListedHost()
    {
        await using var server = new RedirectServer();
        server.Route("/cross", RedirectStep.Moved(server.UrlAs("127.0.0.2", "/ok")));
        server.Route("/ok", RedirectStep.Ok("<html><body>landed</body></html>"));

        var (downloader, _) = this.CreateDownloader();
        downloader.FollowRedirects = true;
        downloader.ApplyRedirectPolicy(new RunRedirectOptions(
            CrossHostPolicy: "allow-list",
            AllowedHosts: ["127.0.0.2"]));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/cross") });

        Assert.True(result.IsSuccess);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task CrossHost_AllowListWithoutHosts_BlocksEverything()
    {
        await using var server = new RedirectServer();
        server.Route("/cross", RedirectStep.Moved(server.UrlAs("127.0.0.2", "/ok")));
        server.Route("/ok", RedirectStep.Ok("<html><body>landed</body></html>"));

        var (downloader, _) = this.CreateDownloader();
        downloader.FollowRedirects = true;
        downloader.ApplyRedirectPolicy(new RunRedirectOptions(CrossHostPolicy: "allow-list"));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/cross") });

        Assert.False(result.IsSuccess);
        Assert.Contains("白名单（0 条", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task MaxRedirects_FromRequest_LimitsHops()
    {
        await using var server = new RedirectServer();
        server.Route("/loop", RedirectStep.Moved("/loop", 302));

        var (downloader, _) = this.CreateDownloader();
        downloader.FollowRedirects = true;
        downloader.ApplyRedirectPolicy(new RunRedirectOptions(MaxRedirects: 2));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url("/loop") });

        Assert.False(result.IsSuccess);
        Assert.Contains("重定向次数超过 2 次", result.ErrorMessage, StringComparison.Ordinal);

        // 首发 1 次 + 跟 2 跳 = 3，第 4 次之前必须停手
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public void RunConfigAudit_RedirectPolicyWired()
    {
        Assert.Contains(nameof(AdvancedCrawlConfiguration.RedirectPolicy), RunConfigAudit.Applied);
        Assert.Contains("RedirectPolicy.AllowedRedirectHosts", RunConfigAudit.PartiallyApplied);
    }

    /// <summary>
    /// 引擎拿到的是装饰器：策略必须穿过这层壳，否则 <c>is IRedirectPolicySink</c> 直接不成立，
    /// 整块策略被静默跳过（本项 E2E 第一次跑就是这么翻车的：站点照样被跨主机打到）。
    /// </summary>
    [Fact]
    public void HeadlessFallbackDownloader_ForwardsRedirectPolicy()
    {
        var primary = new RecordingDownloader();
        var fallback = new RecordingDownloader();

        var shell = new CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader(
            primary,
            fallback,
            NullLogger<CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader>.Instance);

        shell.ApplyRedirectPolicy(new RunRedirectOptions("allow-list", ["cdn.example.com"], 2));

        Assert.NotNull(primary.LastOptions);
        Assert.NotNull(fallback.LastOptions);
        Assert.Equal("allow-list", primary.LastOptions!.CrossHostPolicy);
        Assert.NotNull(primary.LastOptions.AllowedHosts);
        Assert.Equal("cdn.example.com", primary.LastOptions.AllowedHosts![0]);
        Assert.Equal(2, primary.LastOptions.MaxRedirects);
    }

    /// <summary>
    /// 只记录参数，不发请求.
    /// </summary>
    private sealed class RecordingDownloader : IDownloader, IRedirectPolicySink
    {
        public RunRedirectOptions? LastOptions { get; private set; }

        public int ConcurrentRequests { get; set; } = 1;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        public void ApplyRedirectPolicy(RunRedirectOptions options) => this.LastOptions = options;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task<DownloadResult> DownloadAsync(CrawlRequest request)
            => Task.FromResult(new DownloadResult { Url = request.Url, IsSuccess = false });

        public Task ShutdownAsync() => Task.CompletedTask;
    }

    private (AdvancedDownloader Downloader, AdvancedCrawlConfiguration Config) CreateDownloader()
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
        return (downloader, config);
    }

    private sealed record RedirectStep(int Status, string? Location, string Body)
    {
        public static RedirectStep Moved(string location, int status = 301) => new(status, location, string.Empty);

        public static RedirectStep Ok(string body) => new(200, null, body);
    }

    /// <summary>
    /// 可脚本化的最小 HTTP 服务：按路径返回 3xx 或 200，并记录每个请求行.
    /// 绑 <c>IPAddress.Any</c> 是为了让 127.0.0.1 与 127.0.0.2 都能连上 ——
    /// 跨主机判据比对的是 Host 字符串，不需要真的换机器。
    /// </summary>
    private sealed class RedirectServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly Dictionary<string, RedirectStep> routes = new(StringComparer.Ordinal);
        private readonly List<string> requests = new();
        private readonly object requestLock = new();

        public RedirectServer()
        {
            this.listener = new TcpListener(IPAddress.Any, 0);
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

        public void Route(string path, RedirectStep step) => this.routes[path] = step;

        public string Url(string path) => this.UrlAs("127.0.0.1", path);

        public string UrlAs(string host, string path) => $"http://{host}:{this.Port}{path}";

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
                        : RedirectStep.Ok("<html><body>missing-route</body></html>");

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
