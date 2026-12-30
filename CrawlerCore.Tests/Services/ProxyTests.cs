using System.Text;
using CrawlerFramework.CrawlerCore.Tests.Downloader;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Services;

/// <summary>
/// 代理链路：配置是否真生效、策略映射、以及"代理挂了不许悄悄直连"。
/// </summary>
public sealed class ProxyTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(Path.GetTempPath(), "crawler-proxy-tests", Guid.NewGuid().ToString("N"));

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
    public void Binder_MissingSection_ReturnsNull()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([]).Build();

        Assert.Null(ProxyOptionsBinder.Read(configuration.GetSection("crawlerConfig:Proxy")));
    }

    [Fact]
    public void Binder_ReadsEnabledUrlsStrategyAndPolicy()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["crawlerConfig:Proxy:enabled"] = "true",
            ["crawlerConfig:Proxy:proxyUrls:0"] = "http://127.0.0.1:8080",
            ["crawlerConfig:Proxy:proxyUrls:1"] = "socks5://127.0.0.1:1080",
            ["crawlerConfig:Proxy:rotationStrategy"] = "byLatency",
            ["crawlerConfig:Proxy:allowDirectFallback"] = "true",
            ["crawlerConfig:Proxy:testUrl"] = "http://127.0.0.1:5399/ping",
            ["crawlerConfig:Proxy:testTimeoutSeconds"] = "3",
        }).Build();

        var options = ProxyOptionsBinder.Read(configuration.GetSection("crawlerConfig:Proxy"));

        Assert.NotNull(options);
        Assert.True(options.Enabled);
        Assert.Equal(2, options.ProxyUrls.Count);
        Assert.Equal("http://127.0.0.1:8080", options.ProxyUrls[0]);
        Assert.Equal(ProxyRotationStrategy.ByLatency, options.RotationStrategy);
        Assert.True(options.AllowDirectFallback);
        Assert.Equal("http://127.0.0.1:5399/ping", options.TestUrl);
        Assert.Equal(3, options.TestTimeoutSeconds);
    }

    [Fact]
    public void Binder_InvalidNumbersAndNamesDegradeToDefaults()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["crawlerConfig:Proxy:enabled"] = "not-a-bool",
            ["crawlerConfig:Proxy:rotationStrategy"] = "nonsense",
            ["crawlerConfig:Proxy:testTimeoutSeconds"] = "abc",
        }).Build();

        var options = ProxyOptionsBinder.Read(configuration.GetSection("crawlerConfig:Proxy"));

        Assert.NotNull(options);
        Assert.False(options.Enabled);
        Assert.Equal(ProxyRotationStrategy.RoundRobin, options.RotationStrategy);
        Assert.Equal(8, options.TestTimeoutSeconds);
    }

    [Theory]
    [InlineData(ProxyRotationStrategy.RoundRobin, ProxySelectionStrategy.RoundRobin)]
    [InlineData(ProxyRotationStrategy.Random, ProxySelectionStrategy.Random)]
    [InlineData(ProxyRotationStrategy.ByLatency, ProxySelectionStrategy.ByLatency)]
    [InlineData(ProxyRotationStrategy.Sticky, ProxySelectionStrategy.Sticky)]
    public void MapStrategy_AllFourValuesAreReal(ProxyRotationStrategy input, ProxySelectionStrategy expected)
    {
        Assert.Equal(expected, ProxyOptionsBinder.MapStrategy(input));
    }

    [Fact]
    public void RoundRobin_StartsFromFirstProxy()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://10.0.0.1:1");
        manager.AddProxyFromString("http://10.0.0.2:1");

        var first = manager.GetNextProxy();

        // 修前是 (index + 1) % count，第一个请求直接跳到第二个代理
        Assert.Equal("10.0.0.1", first!.Host);
        Assert.Equal("10.0.0.2", manager.GetNextProxy()!.Host);
        Assert.Equal("10.0.0.1", manager.GetNextProxy()!.Host);
    }

    [Fact]
    public void RecordSuccess_AveragesLatency()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://10.0.0.1:1");
        var proxy = manager.GetNextProxy()!;

        manager.RecordSuccess(proxy, 100);
        manager.RecordSuccess(proxy, 300);

        Assert.Equal(2, proxy.LatencySamples);
        Assert.Equal(300, proxy.LastLatencyMs);
        Assert.Equal(200, proxy.AverageLatencyMs);
    }

    [Fact]
    public void ByLatency_TriesUnsampledFirstThenPicksFastest()
    {
        var manager = new ProxyManager(null) { Strategy = ProxySelectionStrategy.ByLatency };
        manager.AddProxyFromString("http://10.0.0.1:1");
        manager.AddProxyFromString("http://10.0.0.2:1");
        var slow = manager.GetAllProxies()[0];
        var fast = manager.GetAllProxies()[1];

        manager.RecordSuccess(slow, 900);
        // fast 还没有样本：先让它跑一次，否则"最快"永远只是已知里最快的
        Assert.Same(fast, manager.GetNextProxy());

        manager.RecordSuccess(fast, 50);
        Assert.Same(fast, manager.GetNextProxy());
    }

    [Fact]
    public void Sticky_KeepsSameProxyUntilFailure()
    {
        var manager = new ProxyManager(null) { Strategy = ProxySelectionStrategy.Sticky };
        manager.AddProxyFromString("http://10.0.0.1:1");
        manager.AddProxyFromString("http://10.0.0.2:1");

        var first = manager.GetNextProxy();
        Assert.Same(first, manager.GetNextProxy());
        Assert.Same(first, manager.GetNextProxy());

        // 钉住的那个失败 → 换人（否则等于把失败率钉在 100%）
        manager.RecordFailure(first!, "timeout");
        var second = manager.GetNextProxy();

        Assert.NotSame(first, second);
    }

    [Fact]
    public void ReplaceProxies_SwapsListAndClearsSticky()
    {
        var manager = new ProxyManager(null) { Strategy = ProxySelectionStrategy.Sticky };
        manager.AddProxyFromString("http://10.0.0.1:1");
        var old = manager.GetNextProxy();

        var count = manager.ReplaceProxies(["http://10.0.0.9:1"]);

        Assert.Equal(1, count);
        Assert.DoesNotContain(old, manager.GetAllProxies());
        Assert.Equal("10.0.0.9", manager.GetNextProxy()!.Host);
    }

    /// <summary>
    /// SOCKS 代理必须按 URI 构造 WebProxy：用 (host, port) 那版重载会被当成 HTTP 代理，
    /// 对 SOCKS 端口发 CONNECT 明文，表现是"代理连上了但每个请求都失败".
    /// </summary>
    [Fact]
    public void SocksProxy_BuildsWebProxyFromUri()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("socks5://10.0.0.1:1080");

        var proxy = manager.GetNextProxy();
        Assert.NotNull(proxy);
        Assert.True(proxy!.IsSocks);

        // HttpProxy 的地址一律是 http，SOCKS 才能保留原协议
        var webProxy = proxy.ToWebProxy();
        Assert.Equal("socks5", webProxy.Address!.Scheme);
        Assert.Equal(1080, webProxy.Address.Port);
    }

    /// <summary>
    /// 配置里写的 host:port:user:pass 在进池子时凭据不许丢（以前 SyncProxies 按归一化地址重建会抹掉）.
    /// </summary>
    [Fact]
    public void SyncProxies_KeepsCredentialsFromInlineUserPass()
    {
        var manager = new ProxyManager(null);

        var result = manager.SyncProxies(["10.0.0.1:8080:alice:secret"]);

        Assert.Equal(1, result.Added);
        var proxy = Assert.Single(manager.GetAllProxies());
        Assert.Equal("alice", proxy.Username);
        Assert.Equal("secret", proxy.Password);
        Assert.Equal("http://10.0.0.1:8080", proxy.Address);
    }

    [Fact]
    public async Task ProxyEnabledButNoneConfigured_ThrowsInsteadOfDirectRequest()
    {
        await using var origin = new MiniHttpServer(Encoding.UTF8.GetBytes("<html>origin</html>"), "text/html");
        var config = new AdvancedCrawlConfiguration { RespectRobotsTxt = false, EnableAntiBotDetection = false, MaxConcurrentTasks = 1 };
        config.RetryPolicy.MaxRetries = 0;
        var manager = new ProxyManager(null);
        var downloader = this.CreateDownloader(config, manager);

        var applied = downloader.ApplyProxyOptions(enabled: true, proxyUrls: [], allowDirectFallback: false);

        Assert.Equal(0, applied);
        Assert.True(downloader.UseProxies);

        // 下载器对外不抛异常（失败会折成 DownloadResult），所以判据是"没成功 + 错误里说清拒绝直连"
        var result = await downloader.DownloadAsync(new CrawlRequest { Url = origin.Url });

        Assert.False(result.IsSuccess);
        Assert.Contains("拒绝直连", result.ErrorMessage);
        // 关键判据：源站一次都没被访问（否则就是把真实 IP 交出去了）
        Assert.Empty(origin.Requests);
    }

    [Fact]
    public async Task AllowDirectFallback_True_DoesHitOrigin()
    {
        await using var origin = new MiniHttpServer(Encoding.UTF8.GetBytes("<html>origin</html>"), "text/html");
        var config = new AdvancedCrawlConfiguration { RespectRobotsTxt = false, EnableAntiBotDetection = false, MaxConcurrentTasks = 1 };
        config.RetryPolicy.MaxRetries = 0;
        var manager = new ProxyManager(null);
        var downloader = this.CreateDownloader(config, manager);

        downloader.ApplyProxyOptions(enabled: true, proxyUrls: [], allowDirectFallback: true);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = origin.Url });

        Assert.True(result.IsSuccess);
        Assert.Contains("origin", result.Content);
        Assert.Single(origin.Requests);
    }

    [Fact]
    public async Task ConfiguredProxy_RequestGoesThroughProxy()
    {
        // 代理：任何请求都回固定正文，并记下收到的请求行（代理形态是绝对 URI）
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("<html>PROXY-PAGE</html>"), "text/html");

        var config = new AdvancedCrawlConfiguration { RespectRobotsTxt = false, EnableAntiBotDetection = false, MaxConcurrentTasks = 1 };
        config.RetryPolicy.MaxRetries = 0;
        var manager = new ProxyManager(null);
        var downloader = this.CreateDownloader(config, manager);

        // 目标地址故意指向一个没人监听的端口：一旦绕过代理就必然失败
        var applied = downloader.ApplyProxyOptions(
            enabled: true,
            proxyUrls: [$"http://127.0.0.1:{proxy.Port}"],
            allowDirectFallback: false);

        Assert.Equal(1, applied);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = "http://127.0.0.1:1/target" });

        Assert.True(result.IsSuccess);
        Assert.Contains("PROXY-PAGE", result.Content);
        var requestLine = Assert.Single(proxy.Requests).Split("\r\n")[0];
        Assert.Contains("http://127.0.0.1:1/target", requestLine);
        Assert.Equal(1, manager.GetAllProxies()[0].SuccessCount);
        Assert.True(manager.GetAllProxies()[0].LatencySamples > 0);
    }

    [Fact]
    public async Task RobotsParser_UsesFactoryClient_SoProxyCoversRobots()
    {
        var robots = Encoding.UTF8.GetBytes("User-agent: *\nDisallow: /blocked\n");
        await using var robotsServer = new MiniHttpServer(robots, "text/plain");

        // 主客户端指向一个连不上的地址：如果解析器没用工厂，就读不到 robots → 按"全允许"处理
        using var deadClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var parser = new CrawlerFramework.CrawlerCore.Robots.RobotsTxtParser(
            null,
            deadClient,
            () => new HttpClient());

        var authority = $"http://127.0.0.1:{robotsServer.Port}";

        Assert.False(await parser.IsAllowedAsync($"{authority}/blocked"));
        Assert.True(await parser.IsAllowedAsync($"{authority}/open"));
    }

    [Fact]
    public async Task RobotsParser_FactoryThrows_TreatedAsNoRobots()
    {
        using var deadClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var parser = new CrawlerFramework.CrawlerCore.Robots.RobotsTxtParser(
            null,
            deadClient,
            () => throw new InvalidOperationException("no proxy and fail-closed"));

        // 取不到 robots 只能"按无 robots 处理"：真正的失败会在页面请求上表现出来
        Assert.True(await parser.IsAllowedAsync("http://127.0.0.1:1/anything"));
    }

    private AdvancedDownloader CreateDownloader(AdvancedCrawlConfiguration config, ProxyManager manager)
    {
        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 1),
            new RotatingUserAgentService(null),
            manager,
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));

        downloader.Timeout = TimeSpan.FromSeconds(10);
        return downloader;
    }
}
