using System.Net;
using System.Text;
using CrawlerFramework.CrawlerCore.Robots;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Robots;

/// <summary>
/// robots.txt 的请求地址必须保留端口，否则非 80/443 的站点每次都要等满超时。
/// </summary>
public sealed class RobotsTxtParserTests
{
    [Fact]
    public async Task IsAllowed_NonDefaultPort_FetchesRobotsFromSamePort()
    {
        var handler = new RecordingHandler("User-agent: *\r\nDisallow: /private\r\n");
        using var httpClient = new HttpClient(handler);
        var parser = new RobotsTxtParser(null, httpClient);

        var disallowed = await parser.IsAllowedAsync("http://127.0.0.1:8141/private/page.html");
        var allowed = await parser.IsAllowedAsync("http://127.0.0.1:8141/public/page.html");

        Assert.False(disallowed);
        Assert.True(allowed);
        Assert.Equal("http://127.0.0.1:8141/robots.txt", handler.RequestedUris.Single());
    }

    [Fact]
    public async Task IsAllowed_DefaultPort_UsesAuthorityAsIs()
    {
        var handler = new RecordingHandler(string.Empty);
        using var httpClient = new HttpClient(handler);
        var parser = new RobotsTxtParser(null, httpClient);

        await parser.IsAllowedAsync("http://example.com/a");

        Assert.Equal("http://example.com/robots.txt", handler.RequestedUris.Single());
    }

    [Fact]
    public async Task ConcurrentFirstPages_SameDomain_FetchRobotsOnce()
    {
        // 真实触发：默认 10 个工作线程、同域并发 2，抓到同域第一批页时两个线程同时 miss，
        // 修前各下一份 robots.txt（普通 Dictionary 并发写还可能直接抛异常）
        var handler = new RecordingHandler("User-agent: *\r\nDisallow: /private\r\n", delay: TimeSpan.FromMilliseconds(60));
        using var httpClient = new HttpClient(handler);
        var parser = new RobotsTxtParser(null, httpClient);

        var tasks = Enumerable.Range(0, 20)
            .Select(i => parser.IsAllowedAsync($"http://127.0.0.1:8141/page{i}.html"))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, Assert.True);
        Assert.Single(handler.RequestedUris);
        Assert.EndsWith("/robots.txt", handler.RequestedUris[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RobotsDownloadFailure_IsCached_PagesDoNotEachPayTheTimeout()
    {
        // robots 挂掉时最坏的不是"允许"，而是"每个页面都重下一次、各等一次超时"——
        // 修前失败不写缓存，一个慢站点会把整站拖成每页 30 秒
        var handler = new ThrowingHandler(delay: TimeSpan.FromMilliseconds(40));
        using var httpClient = new HttpClient(handler);
        var parser = new RobotsTxtParser(null, httpClient);

        var tasks = Enumerable.Range(0, 20)
            .Select(i => parser.IsAllowedAsync($"http://127.0.0.1:8142/page{i}.html"))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, Assert.True);          // 取不到规则按允许处理
        Assert.Equal(1, handler.Attempts);         // 只尝试一次
    }

    [Fact]
    public async Task Initialize_ClearsCache_NextRunRefetchesRobots()
    {
        // 长驻进程跨运行复用同一实例：不清缓存的话，站点改了规则要等重启才生效
        var handler = new RecordingHandler("User-agent: *\r\nDisallow: /private\r\n");
        using var httpClient = new HttpClient(handler);
        var parser = new RobotsTxtParser(null, httpClient);

        await parser.InitializeAsync();
        await parser.IsAllowedAsync("http://127.0.0.1:8141/a");
        Assert.Single(handler.RequestedUris);

        await parser.InitializeAsync();
        await parser.IsAllowedAsync("http://127.0.0.1:8141/b");
        Assert.Equal(2, handler.RequestedUris.Count);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly TimeSpan delay;
        private int attempts;

        public ThrowingHandler(TimeSpan delay) => this.delay = delay;

        public int Attempts => Volatile.Read(ref this.attempts);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.attempts);
            await Task.Delay(this.delay, cancellationToken);
            throw new HttpRequestException("simulated robots.txt outage");
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string body;
        private readonly TimeSpan delay;

        public RecordingHandler(string body, TimeSpan? delay = null)
        {
            this.body = body;
            this.delay = delay ?? TimeSpan.Zero;
        }

        public List<string> RequestedUris { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (this.RequestedUris)
            {
                this.RequestedUris.Add(request.RequestUri!.ToString());
            }

            if (this.delay > TimeSpan.Zero)
            {
                await Task.Delay(this.delay, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(this.body, Encoding.UTF8, "text/plain"),
            };
        }
    }
}