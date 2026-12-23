// <copyright file="ProxySupplierTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Services;

using System.Net;
using System.Text;
using CrawlerFramework.CrawlerDownloader.Services;
using Xunit;

/// <summary>
/// 代理供应商拉取与续期：格式解析不猜、失败不清空池子、空列表不动池子、同一代理的计数不能丢。
/// </summary>
public sealed class ProxySupplierTests
{
    /// <summary>
    /// 纯文本列表：一行一个，注释行跳过，带备注的行取前半段。
    /// </summary>
    [Fact]
    public void ParseEntries_TextLines_SkipsCommentsAndTrailingNotes()
    {
        var body = """
            # 供应商给的列表
            10.0.0.1:8080
            http://10.0.0.2:3128  # 备用
            10.0.0.1:8080

            garbage-without-port
            """ + "\n";

        var parsed = ProxySupplierClient.ParseEntries(body);

        Assert.Equal(new[] { "http://10.0.0.1:8080", "http://10.0.0.2:3128" }, parsed.Entries.ToArray());
        Assert.Equal(1, parsed.Rejected);
    }

    /// <summary>
    /// JSON 数组里既可能是字符串，也可能是对象（host+port 或 ip+port）。
    /// </summary>
    [Fact]
    public void ParseEntries_JsonArray_MixesStringsAndObjects()
    {
        var body = """
            [
              "10.0.0.1:8080",
              { "host": "10.0.0.2", "port": 3128 },
              { "ip": "10.0.0.3", "port": 8888 }
            ]
            """;

        var parsed = ProxySupplierClient.ParseEntries(body);

        Assert.Equal(3, parsed.Entries.Count);
        Assert.Contains("http://10.0.0.1:8080", parsed.Entries);
        Assert.Contains("http://10.0.0.2:3128", parsed.Entries);
        Assert.Contains("http://10.0.0.3:8888", parsed.Entries);
    }

    /// <summary>
    /// 包了一层的 JSON（data / proxies / list）要能钻进去，不能整轮判空。
    /// </summary>
    [Fact]
    public void ParseEntries_JsonEnvelope_FindsNestedList()
    {
        var body = """{"code":0,"data":{"proxies":[{"proxy":"10.0.0.9:9000"}]}}""";

        var parsed = ProxySupplierClient.ParseEntries(body);

        Assert.Equal("http://10.0.0.9:9000", Assert.Single(parsed.Entries));
    }

    /// <summary>
    /// 空响应体与纯注释都解析出 0 个，这是"供应商没给东西"，不是格式错误。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("# 今天没有可用代理\n")]
    public void ParseEntries_EmptyInput_ReturnsEmpty(string body)
    {
        Assert.Empty(ProxySupplierClient.ParseEntries(body).Entries);
    }

    /// <summary>
    /// 非 http/https 的地址一律拒绝：这是个外部注入点，别让它变成任意协议客户端。
    /// </summary>
    [Fact]
    public async Task FetchAsync_NonHttpUrl_Fails()
    {
        var client = new ProxySupplierClient(null, new StubHandler(_ => Text("x")));

        var result = await client.FetchAsync("file:///etc/passwd", null);

        Assert.False(result.Success);
        Assert.Contains("http/https", result.Error);
    }

    /// <summary>
    /// 401 必须如实报成失败，不能当成"列表为空"——两者的处置完全不同。
    /// </summary>
    [Fact]
    public async Task FetchAsync_Unauthorized_ReportsStatus()
    {
        var client = new ProxySupplierClient(
            null,
            new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)));

        var result = await client.FetchAsync("https://supplier.test/api", "k");

        Assert.False(result.Success);
        Assert.Equal("HTTP 401", result.Error);
    }

    /// <summary>
    /// API Key 走请求头（Authorization: Bearer），不进 URL——URL 会进日志。
    /// </summary>
    [Fact]
    public async Task FetchAsync_SendsApiKeyInHeaderOnly()
    {
        HttpRequestMessage? seen = null;
        var client = new ProxySupplierClient(
            null,
            new StubHandler(request =>
            {
                seen = request;
                return Text("10.0.0.1:8080");
            }));

        var result = await client.FetchAsync("https://supplier.test/api", "secret-key");

        Assert.True(result.Success);
        Assert.NotNull(seen);
        Assert.Equal("Bearer secret-key", seen!.Headers.GetValues("Authorization").Single());
        Assert.Equal("https://supplier.test/api", seen.RequestUri!.ToString());
    }

    /// <summary>
    /// 拉取失败时池子必须原封不动：供应商挂了不能让所有请求一起停摆。
    /// </summary>
    [Fact]
    public async Task Refresher_FetchFailure_LeavesPoolIntact()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://10.0.0.1:8080");
        var refresher = new ProxyPoolRefresher(
            manager,
            new ProxySupplierClient(null, new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))));

        refresher.Configure("https://supplier.test/api", "K", 5, 10);
        var result = await refresher.RunOnceAsync();

        Assert.False(result.Success);
        Assert.Contains("HTTP 500", refresher.LastError);
        Assert.Equal(1, refresher.FailureCount);
        Assert.Single(manager.GetAllProxies());
    }

    /// <summary>
    /// 供应商返回 0 个不能当成"清空指令"：配额用完/Key 过期都会这样，清池子等于自毁。
    /// </summary>
    [Fact]
    public async Task Refresher_EmptyList_DoesNotClearPool()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://10.0.0.1:8080");
        var refresher = new ProxyPoolRefresher(
            manager,
            new ProxySupplierClient(null, new StubHandler(_ => Text("# 暂无可用\n"))));

        refresher.Configure("https://supplier.test/api", "K", 5, 10);
        var result = await refresher.RunOnceAsync();

        Assert.False(result.Success);
        Assert.Contains("0 个", refresher.LastError);
        Assert.Single(manager.GetAllProxies());
    }

    /// <summary>
    /// 续期是"差集更新"：没变的代理保留成败计数，新出现的补进来，消失的移出去。
    /// </summary>
    [Fact]
    public async Task Refresher_RotatedList_KeepsCountersOfSurvivors()
    {
        var manager = new ProxyManager(null);
        var body = "10.0.0.1:8080\n10.0.0.2:8080\n";
        var refresher = new ProxyPoolRefresher(
            manager,
            new ProxySupplierClient(null, new StubHandler(_ => Text(body))));
        refresher.Configure("https://supplier.test/api", "K", 5, 10);

        var first = await refresher.RunOnceAsync();
        Assert.True(first.Success);
        Assert.Equal(2, manager.GetAllProxies().Count);

        var survivor = manager.GetAllProxies().Single(p => p.Host == "10.0.0.2");
        manager.RecordSuccess(survivor, 12.5);

        body = "10.0.0.2:8080\n10.0.0.3:8080\n";
        var second = await refresher.RunOnceAsync();

        Assert.True(second.Success);
        var addresses = manager.GetAllProxies().Select(p => p.Address).OrderBy(a => a).ToArray();
        Assert.Equal(new[] { "http://10.0.0.2:8080", "http://10.0.0.3:8080" }, addresses);
        Assert.Equal(1, survivor.SuccessCount);
        Assert.Equal(12.5d, survivor.AverageLatencyMs, 3);
        Assert.Equal(1, second.Applied!.Added);
        Assert.Equal(1, second.Applied.Removed);
        Assert.Equal(1, second.Applied.Kept);
    }

    /// <summary>
    /// 手填的静态代理不能被供应商覆盖掉：两者共存，供应商只管自己那一份。
    /// </summary>
    [Fact]
    public async Task Refresher_KeepsStaticConfiguredProxies()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://static.test:8080");
        var refresher = new ProxyPoolRefresher(
            manager,
            new ProxySupplierClient(null, new StubHandler(_ => Text("10.0.0.1:8080"))));
        refresher.Configure("https://supplier.test/api", "K", 5, 10);

        await refresher.RunOnceAsync();
        await refresher.RunOnceAsync();

        var addresses = manager.GetAllProxies().Select(p => p.Address).ToList();
        Assert.Equal(2, addresses.Count);
        Assert.Contains("http://static.test:8080", addresses);
        Assert.Contains("http://10.0.0.1:8080", addresses);
        Assert.Single(manager.SupplierAddresses);
    }

    /// <summary>
    /// 间隔写 0 就是关掉；没配地址同样不跑，并且要说清原因。
    /// </summary>
    [Fact]
    public async Task Refresher_Disabled_SkipsWithReason()
    {
        var manager = new ProxyManager(null);
        var refresher = new ProxyPoolRefresher(manager, new ProxySupplierClient(null, new StubHandler(_ => Text("x"))));

        refresher.Configure("https://supplier.test/api", "K", 0, 10);
        var result = await refresher.RunOnceAsync();

        Assert.True(result.Skipped);
        Assert.False(refresher.Enabled);
        Assert.Contains("间隔", refresher.SkipReason);
        Assert.Empty(manager.GetAllProxies());
    }

    /// <summary>
    /// API Key 从环境变量读，不落到配置文件里；显示地址时要去掉 query（可能带 token）。
    /// </summary>
    [Fact]
    public void Refresher_ReadsKeyFromEnvironmentAndMasksUrl()
    {
        var refresher = new ProxyPoolRefresher(
            new ProxyManager(null),
            new ProxySupplierClient(null, new StubHandler(_ => Text("x"))),
            null,
            name => name == "MY_PROXY_KEY" ? "from-env" : null);

        refresher.Configure("https://supplier.test/api?token=leak", "MY_PROXY_KEY", 5, 10);

        Assert.Equal("MY_PROXY_KEY", refresher.ApiKeyVariable);
        Assert.False(refresher.ApiKeyVariableEmpty);
        Assert.Equal("https://supplier.test/api", refresher.MaskedSupplierUrl);
        Assert.DoesNotContain("token", refresher.MaskedSupplierUrl);
    }

    /// <summary>
    /// 池子对齐本身也要保序：轮询顺序按期望列表，不能因为"字典里先有"就换顺序。
    /// </summary>
    [Fact]
    public void SyncProxies_FollowsDesiredOrder()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://b.test:8080");
        manager.AddProxyFromString("http://a.test:8080");

        manager.SyncProxies(["http://a.test:8080", "http://b.test:8080"]);

        var addresses = manager.GetAllProxies().Select(p => p.Address).ToArray();
        Assert.Equal(new[] { "http://a.test:8080", "http://b.test:8080" }, addresses);
    }

    /// <summary>
    /// 解析不出的地址直接丢弃，不能进池子变成"永远选不中但占位"的垃圾项。
    /// </summary>
    [Fact]
    public void SyncProxies_DropsUnparsableAddresses()
    {
        var manager = new ProxyManager(null);

        var result = manager.SyncProxies(["http://a.test:8080", "not-a-proxy"]);

        Assert.Equal(1, result.Total);
        Assert.Single(manager.GetAllProxies());
    }

    private static HttpResponseMessage Text(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        };
    }

    /// <summary>
    /// 按请求返回预设响应的 handler；只实现测试需要的部分。
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            this.respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(this.respond(request));
        }
    }
}
