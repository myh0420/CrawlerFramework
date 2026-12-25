// <copyright file="SupplierAddressGuardTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Services;

using System.Net;
using System.Net.Sockets;
using System.Text;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 供应商地址校验：通配白名单只允许公网、精确点名不做地址限制、解析与连接必须是同一份结果。
/// </summary>
/// <remarks>
/// 这里有两类用例：纯静态判定（地址段分类、命中类别、判定结果）和真实 socket 集成
/// （用 <see cref="TcpListener"/> 起一个最简 HTTP 服务，注入 resolver 验证"解析到私网被拦时服务端一次都没被连接"）。
/// </remarks>
public sealed class SupplierAddressGuardTests
{
    /// <summary>
    /// 内网/环回/链路本地/保留段的地址必须被认出来.
    /// </summary>
    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("192.0.2.10")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void IsPrivateOrReserved_PrivateAndReservedRanges(string address)
    {
        Assert.True(SupplierAddressGuard.IsPrivateOrReserved(IPAddress.Parse(address)));
    }

    /// <summary>
    /// 公网地址不能被误伤：白名单通配的供应商绝大多数解析到这里.
    /// </summary>
    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("172.15.255.255")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.1")]
    [InlineData("2001:4860:4860::8888")]
    public void IsPrivateOrReserved_PublicAddresses(string address)
    {
        Assert.False(SupplierAddressGuard.IsPrivateOrReserved(IPAddress.Parse(address)));
    }

    /// <summary>
    /// 命中类别必须区分"精确点名"和"通配覆盖"：地址校验只对后者生效.
    /// </summary>
    [Fact]
    public void Match_DistinguishesExactAndWildcard()
    {
        Assert.Equal(SupplierHostMatch.Any, SupplierHostAllowList.Match("anything.test", 443, []));
        Assert.Equal(SupplierHostMatch.None, SupplierHostAllowList.Match("anything.test", 443, ["supplier.test"]));
        Assert.Equal(SupplierHostMatch.Exact, SupplierHostAllowList.Match("supplier.test", 443, ["supplier.test"]));
        Assert.Equal(SupplierHostMatch.Wildcard, SupplierHostAllowList.Match("api.supplier.test", 443, ["*.supplier.test"]));
    }

    /// <summary>
    /// 同一个主机同时被精确项与通配项覆盖时按精确算：用户写死了名字，就别因为别处的通配再拦他.
    /// </summary>
    [Fact]
    public void Match_ExactWinsOverWildcard()
    {
        Assert.Equal(
            SupplierHostMatch.Exact,
            SupplierHostAllowList.Match("api.supplier.test", 443, ["*.supplier.test", "api.supplier.test"]));
    }

    /// <summary>
    /// 通配匹配裸域名不算命中：`*.supplier.test` 覆盖子域，不覆盖 supplier.test 本身.
    /// </summary>
    [Fact]
    public void Match_WildcardDoesNotCoverBareDomain()
    {
        Assert.Equal(SupplierHostMatch.None, SupplierHostAllowList.Match("supplier.test", 443, ["*.supplier.test"]));
        Assert.Equal(SupplierHostMatch.None, SupplierHostAllowList.Match("notsupplier.test", 443, ["*.supplier.test"]));
    }

    /// <summary>
    /// 精确点名 + 私网地址：放行（本地开发、内网部署就是这么用的）.
    /// </summary>
    [Fact]
    public void Check_ExactHost_AllowsPrivateAddress()
    {
        var decision = SupplierAddressGuard.Check(
            SupplierHostMatch.Exact,
            "127.0.0.1",
            [IPAddress.Loopback]);

        Assert.True(decision.Allowed);
        Assert.Equal([IPAddress.Loopback], decision.Addresses);
    }

    /// <summary>
    /// 空白名单（Any）仍然拦私网/保留地址：公网放行，回环拒绝.
    /// </summary>
    /// <remarks>
    /// 第 80 项推翻本用例原来的断言（原名 <c>Check_AnyAllowlist_DoesNotInspectAddresses</c>，
    /// 断言"空白名单只校验协议、127.0.0.1 也放行"）。理由：<c>supplierAllowedHosts</c> 的
    /// appsettings 默认值就是 <c>[]</c>，"空白名单 = 什么地址都能打"等于 SSRF 开箱即得 ——
    /// 能改配置的人可以让服务端访问回环、内网和云元数据。需要访问内网时把主机精确写进白名单
    /// （<c>Exact</c> 分支不限制地址）。
    /// </remarks>
    [Fact]
    public void Check_AnyAllowlist_StillRejectsPrivateAddress()
    {
        var loopback = SupplierAddressGuard.Check(SupplierHostMatch.Any, "127.0.0.1", [IPAddress.Loopback]);
        Assert.False(loopback.Allowed);
        Assert.Contains("非公网", loopback.Error);

        var metadata = SupplierAddressGuard.Check(
            SupplierHostMatch.Any,
            "169.254.169.254",
            [IPAddress.Parse("169.254.169.254")]);
        Assert.False(metadata.Allowed);

        var publicHost = SupplierAddressGuard.Check(
            SupplierHostMatch.Any,
            "supplier.test",
            [IPAddress.Parse("8.8.8.8")]);
        Assert.True(publicHost.Allowed);
        Assert.Equal([IPAddress.Parse("8.8.8.8")], publicHost.Addresses);
    }

    /// <summary>
    /// 通配命中 + 私网解析：整体拒绝，错误里要同时有主机名和那个地址.
    /// </summary>
    [Fact]
    public void Check_WildcardHost_RejectsPrivateAddress()
    {
        var decision = SupplierAddressGuard.Check(
            SupplierHostMatch.Wildcard,
            "evil.supplier.test",
            [IPAddress.Loopback]);

        Assert.False(decision.Allowed);
        Assert.Contains("evil.supplier.test", decision.Error);
        Assert.Contains("127.0.0.1", decision.Error);
        Assert.Contains("非公网", decision.Error);
    }

    /// <summary>
    /// 混合解析（一个公网 + 一个私网）同样拒绝：挑公网那个去连，正是 rebinding 想要的余地.
    /// </summary>
    [Fact]
    public void Check_WildcardHost_RejectsMixedResolution()
    {
        var decision = SupplierAddressGuard.Check(
            SupplierHostMatch.Wildcard,
            "api.supplier.test",
            [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.5")]);

        Assert.False(decision.Allowed);
        Assert.Contains("10.0.0.5", decision.Error);
    }

    /// <summary>
    /// 通配 + 全公网：放行，地址去重后返回（去重后就是实际要连的候选）.
    /// </summary>
    [Fact]
    public void Check_WildcardHost_AllowsPublicAddresses()
    {
        var decision = SupplierAddressGuard.Check(
            SupplierHostMatch.Wildcard,
            "api.supplier.test",
            [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.8.8"), IPAddress.Parse("1.1.1.1")]);

        Assert.True(decision.Allowed);
        Assert.Equal(2, decision.Addresses.Count);
    }

    /// <summary>
    /// 解析不出地址时直接拒绝，不能让连接层自己去再解析一次（那次解析不受校验）.
    /// </summary>
    [Fact]
    public void Check_WildcardHost_RejectsEmptyResolution()
    {
        var decision = SupplierAddressGuard.Check(SupplierHostMatch.Wildcard, "api.supplier.test", []);

        Assert.False(decision.Allowed);
        Assert.Contains("解析不到", decision.Error);
    }

    /// <summary>
    /// 通配白名单 + 域名解析到私网：请求一次都不能发出去.
    /// </summary>
    [Fact]
    public async Task FetchAsync_WildcardHost_PrivateResolution_SendsNoRequest()
    {
        await using var server = new MiniHttpServer("10.0.0.1:8080");
        var client = new ProxySupplierClient(
            null,
            null,
            (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));

        var result = await client.FetchAsync(
            $"http://api.supplier.test:{server.Port}/list",
            null,
            5,
            default,
            ["*.supplier.test"]);

        Assert.False(result.Success);
        Assert.Contains("非公网", result.Error);
        Assert.Contains("127.0.0.1", result.Error);
        Assert.Empty(result.ResolvedAddresses);
        Assert.Equal(0, server.Requests);
    }

    /// <summary>
    /// 精确点名 + 同一份解析结果：放行并真的连上，连的就是校验过的那个 IP.
    /// </summary>
    [Fact]
    public async Task FetchAsync_ExactHost_ConnectsToCheckedAddress()
    {
        await using var server = new MiniHttpServer("10.0.0.1:8080\n10.0.0.2:8080\n");
        var client = new ProxySupplierClient(
            null,
            null,
            (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));

        var result = await client.FetchAsync(
            $"http://api.supplier.test:{server.Port}/list",
            null,
            5,
            default,
            ["api.supplier.test"]);

        Assert.True(result.Success);
        Assert.Collection(
            result.Entries.OrderBy(entry => entry, StringComparer.Ordinal),
            first => Assert.Equal("http://10.0.0.1:8080", first),
            second => Assert.Equal("http://10.0.0.2:8080", second));
        Assert.Equal(new[] { "127.0.0.1" }, result.ResolvedAddresses.ToArray());
        Assert.Equal(1, server.Requests);
    }

    /// <summary>
    /// 空白名单 + 回环 IP 字面量：拒绝，且一个 TCP 都不建.
    /// </summary>
    /// <remarks>
    /// 第 80 项推翻本用例原来的断言（原名 <c>FetchAsync_EmptyAllowlist_IpLiteralSkipsDns</c>，
    /// 断言"空白名单下 127.0.0.1 直接连、老部署行为不变"）。改成"空白名单仍拦私网/保留地址"
    /// 之后这条路径必然被拒 —— 这正是要堵的洞。要访问本机供应商，把 <c>127.0.0.1</c> 写进
    /// <c>supplierAllowedHosts</c>（精确项不限地址），见 <c>FetchAsync_ExactHost_ConnectsToCheckedAddress</c>。
    /// </remarks>
    [Fact]
    public async Task FetchAsync_EmptyAllowlist_RejectsLoopbackLiteral()
    {
        await using var server = new MiniHttpServer("10.0.0.1:8080");
        var client = new ProxySupplierClient(
            null,
            null,
            (_, _) => throw new InvalidOperationException("字面量地址不该查 DNS"));

        var result = await client.FetchAsync($"http://127.0.0.1:{server.Port}/list", null, 5);

        Assert.False(result.Success);
        Assert.Contains("非公网", result.Error);
        Assert.Contains("127.0.0.1", result.Error);
        Assert.Empty(result.ResolvedAddresses);
        Assert.Equal(0, server.Requests);
    }

    /// <summary>
    /// 续期器要把"连到了哪个 IP"记下来，接口和日志才有得看.
    /// </summary>
    [Fact]
    public async Task Refresher_RecordsDialedAddresses()
    {
        await using var server = new MiniHttpServer("10.0.0.1:8080");
        var manager = new ProxyManager(null);
        var refresher = new ProxyPoolRefresher(
            manager,
            new ProxySupplierClient(null, null, (_, _) => Task.FromResult(new[] { IPAddress.Loopback })));

        refresher.Configure($"http://api.supplier.test:{server.Port}/list", "K", 5, 5, ["api.supplier.test"]);
        var result = await refresher.RunOnceAsync();

        Assert.True(result.Success);
        Assert.Equal(new[] { "127.0.0.1" }, refresher.LastAddresses.ToArray());
        Assert.Equal(new[] { "127.0.0.1" }, result.Addresses.ToArray());
    }

    /// <summary>
    /// 最简 HTTP 服务：只为让 ConnectCallback 真有东西可连，并记录被连接过几次.
    /// </summary>
    private sealed class MiniHttpServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task loop;
        private int requests;

        public MiniHttpServer(string body)
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            this.loop = Task.Run(() => this.AcceptLoopAsync(body));
        }

        public int Port { get; }

        public int Requests => Volatile.Read(ref this.requests);

        public async ValueTask DisposeAsync()
        {
            await this.cts.CancelAsync().ConfigureAwait(false);
            this.listener.Stop();
            try
            {
                await this.loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 取消导致的收尾异常，忽略
            }

            this.cts.Dispose();
        }

        private async Task AcceptLoopAsync(string body)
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

                using (client)
                {
                    Interlocked.Increment(ref this.requests);
                    var stream = client.GetStream();

                    // 读掉请求头（读到空行为止）；这里不解析，够用就行
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    while (await reader.ReadLineAsync().ConfigureAwait(false) is { Length: > 0 })
                    {
                    }

                    var payload = Encoding.UTF8.GetBytes(body);
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head).ConfigureAwait(false);
                    await stream.WriteAsync(payload).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
