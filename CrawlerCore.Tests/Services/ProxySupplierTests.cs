// <copyright file="ProxySupplierTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Services;

using System.Net;
using System.Text;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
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
    /// 白名单为空 = 不限制主机（兼容默认值），不能变成"什么都不许".
    /// </summary>
    [Fact]
    public void IsHostAllowed_EmptyAllowlist_AllowsAnyHost()
    {
        Assert.True(ProxySupplierClient.IsHostAllowed("127.0.0.1", 9200, []));
        Assert.True(ProxySupplierClient.IsHostAllowed("supplier.test", 443, null));
    }

    /// <summary>
    /// 精确匹配大小写不敏感；通配只匹配子域，不匹配裸域名、也不匹配"后缀相同的别的域名".
    /// </summary>
    [Theory]
    [InlineData("supplier.test", "Supplier.Test", true)]
    [InlineData("supplier.test", "api.supplier.test", false)]
    [InlineData("*.supplier.test", "api.supplier.test", true)]
    [InlineData("*.supplier.test", "a.b.supplier.test", true)]
    [InlineData("*.supplier.test", "supplier.test", false)]
    [InlineData("*.supplier.test", "notsupplier.test", false)]
    [InlineData("supplier.test", "evil.test", false)]
    public void IsHostAllowed_MatchRules(string pattern, string host, bool expected)
    {
        // 条目不带端口 = 该主机任意端口，所以这里用 443 与 8443 结果相同
        Assert.Equal(expected, ProxySupplierClient.IsHostAllowed(host, 443, [pattern]));
        Assert.Equal(expected, ProxySupplierClient.IsHostAllowed(host, 8443, [pattern]));
    }

    /// <summary>
    /// 白名单条目只接受 host 或 host:port：协议、路径、裸星号都是"看着配了、实际匹配不上"的写法，必须拒。
    /// </summary>
    [Theory]
    [InlineData("https://supplier.test", false)]
    [InlineData("supplier.test/api", false)]
    [InlineData("*", false)]
    [InlineData("a..b", false)]
    [InlineData("supplier.test:", false)]
    [InlineData("supplier.test:0", false)]
    [InlineData("supplier.test:65536", false)]
    [InlineData("supplier.test:abc", false)]
    [InlineData("[::1]:8080", false)]
    [InlineData("-.test", true)]
    [InlineData("*.supplier.test", true)]
    [InlineData(" supplier.test ", true)]
    [InlineData("supplier.test:8443", true)]
    [InlineData("*.supplier.test:8443", true)]
    public void TryNormalizeAllowedHost_RejectsDecoratedEntries(string entry, bool expected)
    {
        Assert.Equal(expected, ProxySupplierClient.TryNormalizeAllowedHost(entry, out _));
    }

    /// <summary>
    /// 端口规范化：去前导零、通配保留前缀；不隐式补默认端口（443/80 要自己写）。
    /// </summary>
    [Theory]
    [InlineData("Supplier.Test:08443", "supplier.test:8443")]
    [InlineData("*.Supplier.Test:443", "*.supplier.test:443")]
    [InlineData("supplier.test", "supplier.test")]
    public void TryNormalizeAllowedHost_NormalizesPort(string entry, string expected)
    {
        Assert.True(ProxySupplierClient.TryNormalizeAllowedHost(entry, out var normalized));
        Assert.Equal(expected, normalized);
    }

    /// <summary>
    /// 端口必须参与命中判定：同主机换端口就是另一个服务（:9200 / :2375 这类），只比主机名等于全放进来。
    /// </summary>
    [Theory]
    [InlineData("supplier.test", "supplier.test:8443", 8443, SupplierHostMatch.Exact, null)]
    [InlineData("supplier.test", "supplier.test:8443", 443, SupplierHostMatch.PortMismatch, null)]
    [InlineData("supplier.test", "supplier.test:443", 443, SupplierHostMatch.Exact, null)]
    [InlineData("supplier.test", "supplier.test", 9200, SupplierHostMatch.Exact, null)]
    [InlineData("api.supplier.test", "*.supplier.test:8443", 8443, SupplierHostMatch.Wildcard, null)]
    [InlineData("api.supplier.test", "*.supplier.test:8443", 443, SupplierHostMatch.None, null)]
    [InlineData("supplier.test", "supplier.test:8443", 443, SupplierHostMatch.PortMismatch, "other.test:8443")]
    public void Match_ConsidersPort(string host, string pattern, int port, SupplierHostMatch expected, string? extra)
    {
        var allowlist = extra == null ? new[] { pattern } : new[] { pattern, extra };

        Assert.Equal(
            expected,
            SupplierHostAllowList.Match(host, port, allowlist));
    }

    /// <summary>
    /// 同主机多条端口：命中的那条算数，不在任何一条里的端口报 PortMismatch（不是"主机不在白名单"）。
    /// </summary>
    [Fact]
    public void Match_SameHostMultiplePorts()
    {
        string[] allowlist = ["supplier.test:5412", "supplier.test:5413"];

        Assert.Equal(SupplierHostMatch.Exact, SupplierHostAllowList.Match("supplier.test", 5413, allowlist));
        Assert.Equal(SupplierHostMatch.PortMismatch, SupplierHostAllowList.Match("supplier.test", 5414, allowlist));
    }

    /// <summary>
    /// 通配条目不带端口就是"该域名下所有子域的所有端口"——这是 OR 语义的直接后果，写明并用测试钉住，
    /// 免得有人以为写了 *.a.com 再写 api.a.com:8443 就能把 api 收窄到 8443。
    /// </summary>
    [Fact]
    public void Match_WildcardWithoutPort_StillCoversExplicitPortSibling()
    {
        string[] allowlist = ["*.supplier.test", "api.supplier.test:8443"];

        Assert.Equal(
            SupplierHostMatch.Wildcard,
            SupplierHostAllowList.Match("api.supplier.test", 9000, allowlist));
    }

    /// <summary>
    /// 端口不符要在"发请求之前"就挡住，并且错误信息指向端口而不是主机。
    /// </summary>
    [Fact]
    public async Task FetchAsync_PortNotInAllowlist_FailsBeforeSending()
    {
        var calls = 0;
        var client = new ProxySupplierClient(
            null,
            new StubHandler(_ =>
            {
                calls++;
                return Text("10.0.0.1:8080");
            }));

        var result = await client.FetchAsync(
            "http://supplier.test:9200/list",
            null,
            allowedHosts: ["supplier.test:5412"]);

        Assert.False(result.Success);
        Assert.Contains("端口", result.Error);
        Assert.DoesNotContain("主机", result.Error);
        Assert.Equal(0, calls);
    }

    /// <summary>
    /// 显式写 :443 要能匹配 https 的默认端口（Uri.Port 已归一，不做"省略即默认"的另算一套）。
    /// </summary>
    [Fact]
    public async Task FetchAsync_ExplicitDefaultPort_MatchesHttpsDefault()
    {
        var client = new ProxySupplierClient(
            null,
            new StubHandler(_ => Text("10.0.0.1:8080")));

        var result = await client.FetchAsync(
            "https://supplier.test/list",
            null,
            allowedHosts: ["supplier.test:443"]);

        Assert.True(result.Success);
        Assert.Single(result.Entries);
    }

    /// <summary>
    /// 重定向跨端口也算换服务：白名单只给了 5412，302 到同主机的 5413 必须拒。
    /// </summary>
    [Fact]
    public async Task FetchAsync_RedirectToDisallowedPort_IsRejected()
    {
        var calls = 0;
        var client = new ProxySupplierClient(
            null,
            new StubHandler(_ =>
            {
                calls++;
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://supplier.test:5413/list2");
                return redirect;
            }));

        var result = await client.FetchAsync(
            "http://supplier.test:5412/list",
            null,
            allowedHosts: ["supplier.test:5412"]);

        Assert.False(result.Success);
        Assert.Contains("重定向被拒绝", result.Error);
        Assert.Contains("端口", result.Error);
        Assert.Equal(1, calls);
    }

    /// <summary>
    /// 主机不在白名单时请求一个字节都不该发出去——"先连上再判断"等于白名单没做.
    /// </summary>
    [Fact]
    public async Task FetchAsync_HostNotInAllowlist_FailsBeforeSending()
    {
        var calls = 0;
        var client = new ProxySupplierClient(
            null,
            new StubHandler(_ =>
            {
                calls++;
                return Text("10.0.0.1:8080");
            }));

        var result = await client.FetchAsync(
            "http://10.1.2.3:5412/list",
            null,
            allowedHosts: ["supplier.test"]);

        Assert.False(result.Success);
        Assert.Contains("不在白名单内", result.Error);
        Assert.Equal(0, calls);
    }

    /// <summary>
    /// 重定向到白名单外必须拒绝——handler 层自动跟随会绕过协议与主机校验，这是经典的 SSRF 绕过点.
    /// </summary>
    [Fact]
    public async Task FetchAsync_RedirectToDisallowedHost_IsRejected()
    {
        var urls = new List<string>();
        var client = new ProxySupplierClient(
            null,
            new StubHandler(request =>
            {
                urls.Add(request.RequestUri!.ToString());
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
                return redirect;
            }));

        var result = await client.FetchAsync(
            "https://supplier.test/list",
            null,
            allowedHosts: ["supplier.test"]);

        Assert.False(result.Success);
        Assert.Contains("重定向被拒绝", result.Error);
        Assert.Equal(0, result.Redirects);
        Assert.Single(urls);
    }

    /// <summary>
    /// 白名单内的同主机重定向要正常跟（供应商换路径很常见），并把跳数如实报出来.
    /// </summary>
    [Fact]
    public async Task FetchAsync_RedirectWithinAllowedHost_IsFollowed()
    {
        var client = new ProxySupplierClient(
            null,
            new StubHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath == "/list")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("/list2", UriKind.Relative);
                    return redirect;
                }

                return Text("10.0.0.1:8080\n10.0.0.2:8080");
            }));

        var result = await client.FetchAsync(
            "https://supplier.test/list",
            null,
            allowedHosts: ["supplier.test"]);

        Assert.True(result.Success);
        Assert.Equal(1, result.Redirects);
        Assert.Equal(2, result.Entries.Count);
    }

    /// <summary>
    /// 鉴权头不能跟着重定向跨主机：白名单里可以有多条主机，302 到另一条就是一次凭据泄露.
    /// </summary>
    [Fact]
    public async Task FetchAsync_RedirectToAnotherAllowedHost_DropsApiKey()
    {
        var seen = new List<(string Host, bool Authorization, bool ApiKey)>();
        var client = new ProxySupplierClient(
            null,
            new StubHandler(request =>
            {
                var host = request.RequestUri!.Host;
                seen.Add((
                    host,
                    request.Headers.Contains("Authorization"),
                    request.Headers.Contains("X-Api-Key")));

                if (host == "a.supplier.test")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://b.supplier.test/list");
                    return redirect;
                }

                return Text("10.0.0.1:8080");
            }));

        var result = await client.FetchAsync(
            "https://a.supplier.test/list",
            "secret-key",
            5,
            default,
            ["*.supplier.test"]);

        Assert.True(result.Success);
        Assert.Equal(1, result.Redirects);
        Assert.Equal(2, seen.Count);
        Assert.True(seen[0].Authorization);
        Assert.True(seen[0].ApiKey);
        Assert.False(seen[1].Authorization);
        Assert.False(seen[1].ApiKey);
    }

    /// <summary>
    /// 同一主机换路径仍要带 Key（/list → /api/list 很常见），丢的只是"跨主机"这一种.
    /// </summary>
    [Fact]
    public async Task FetchAsync_RedirectWithinSameHost_KeepsApiKey()
    {
        var seen = new List<(string Path, bool Authorization, bool ApiKey)>();
        var client = new ProxySupplierClient(
            null,
            new StubHandler(request =>
            {
                seen.Add((
                    request.RequestUri!.AbsolutePath,
                    request.Headers.Contains("Authorization"),
                    request.Headers.Contains("X-Api-Key")));

                if (request.RequestUri.AbsolutePath == "/list")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("/api/list", UriKind.Relative);
                    return redirect;
                }

                return Text("10.0.0.1:8080");
            }));

        var result = await client.FetchAsync(
            "https://supplier.test/list",
            "secret-key",
            5,
            default,
            ["supplier.test"]);

        Assert.True(result.Success);
        Assert.Equal(2, seen.Count);
        Assert.All(seen, item =>
        {
            Assert.True(item.Authorization);
            Assert.True(item.ApiKey);
        });
    }

    /// <summary>
    /// 跳数有上限：无限 302 不能把一次拉取变成死循环.
    /// </summary>
    [Fact]
    public async Task FetchAsync_TooManyRedirects_Fails()
    {
        var client = new ProxySupplierClient(
            null,
            new StubHandler(request =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("/next", UriKind.Relative);
                return redirect;
            }));

        var result = await client.FetchAsync(
            "https://supplier.test/list",
            null,
            allowedHosts: ["supplier.test"]);

        Assert.False(result.Success);
        Assert.Contains("重定向次数超过", result.Error);
        Assert.Equal(ProxySupplierClient.MaxRedirects, result.Redirects);
    }

    /// <summary>
    /// 3xx 没有 Location 时如实报失败，不要当成成功去解析空响应.
    /// </summary>
    [Fact]
    public async Task FetchAsync_RedirectWithoutLocation_Fails()
    {
        var client = new ProxySupplierClient(
            null,
            new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)));

        var result = await client.FetchAsync(
            "https://supplier.test/list",
            null,
            allowedHosts: ["supplier.test"]);

        Assert.False(result.Success);
        Assert.Contains("缺少 Location", result.Error);
    }

    /// <summary>
    /// 续期器的白名单要能配置、能回读；非法条目被丢弃而不是把整条白名单废掉.
    /// </summary>
    [Fact]
    public void Refresher_Configure_KeepsOnlyValidAllowlistEntries()
    {
        var refresher = new ProxyPoolRefresher(new ProxyManager(null), new ProxySupplierClient());

        refresher.Configure(
            "https://supplier.test/list",
            "K",
            5,
            10,
            ["*.supplier.test", "https://bad.test", " bad.test ", string.Empty]);

        Assert.True(refresher.AllowlistEnforced);
        Assert.Equal(new[] { "*.supplier.test", "bad.test" }, refresher.AllowedHosts.ToArray());
    }

    /// <summary>
    /// 空白名单 = 未启用白名单，接口上必须能看出"内网地址目前挡不住".
    /// </summary>
    [Fact]
    public void Refresher_EmptyAllowlist_IsNotEnforced()
    {
        var refresher = new ProxyPoolRefresher(new ProxyManager(null), new ProxySupplierClient());
        refresher.Configure("https://supplier.test/list", "K", 5, 10);

        Assert.False(refresher.AllowlistEnforced);
        Assert.Empty(refresher.AllowedHosts);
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
