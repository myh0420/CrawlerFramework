// <copyright file="BackendProbeTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Hosting;

using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using CrawlerFramework.CrawlerCore.Hosting;
using Xunit;
using Xunit.Abstractions;

/// <summary>
/// 桌面壳那两条探测规则：端口上有没有人、那个人是不是我们的后端。
/// </summary>
/// <remarks>
/// <para>补的是覆盖缺口：这两条判错，壳的后果是"再拉一个实例、在 5180 上白等 120 秒超时"
/// （第 131 项实测过一次），而它们原本只靠真机双击验证。</para>
/// <para>用例里的假后端是本机 <see cref="TcpListener"/> 手写的一次性 HTTP 响应，
/// 不依赖 Kestrel、不占固定端口、每条都在毫秒级完成。</para>
/// </remarks>
public sealed class BackendProbeTests
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(250);

    private readonly ITestOutputHelper _output;

    public BackendProbeTests(ITestOutputHelper output) => _output = output;

    /// <summary>端口上真有人监听时，预检要认出来（否则壳会跳过所有候选端口，改成自己再拉一个实例）。</summary>
    [Fact]
    public async Task IsPortListeningAsync_ReturnsTrue_WhenSomeoneListens()
    {
        await using var server = new StubHttpServer(200, "{}");

        var listening = await BackendProbe.IsPortListeningAsync(server.Port, ProbeTimeout, CancellationToken.None);

        Assert.True(listening);
    }

    /// <summary>端口上没人监听时返回 false，而不是抛异常。</summary>
    [Fact]
    public async Task IsPortListeningAsync_ReturnsFalse_WhenNobodyListens()
    {
        var port = ReserveThenReleasePort();

        var listening = await BackendProbe.IsPortListeningAsync(port, ProbeTimeout, CancellationToken.None);

        Assert.False(listening);
    }

    /// <summary>顶层 status 是 healthy：这才是"可以连"。</summary>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsTrue_OnHealthyStatus()
    {
        await using var server = new StubHttpServer(200, """{"status":"healthy","storageReady":true}""");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.True(healthy);
    }

    /// <summary>初始化期顶层 status 是 starting：壳必须继续等，不能当成就绪。</summary>
    /// <remarks>建表要几十秒，这期间进程能收请求但后端还不能用；当成就绪会让页面立刻报一堆接口错误。</remarks>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsFalse_OnStartingStatus()
    {
        await using var server = new StubHttpServer(200, """{"status":"starting","storageState":"CreatingTables"}""");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.False(healthy);
    }

    /// <summary>能力降级时顶层 status 是 degraded：同样不算就绪。</summary>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsFalse_OnDegradedStatus()
    {
        await using var server = new StubHttpServer(200, """{"status":"degraded","capabilities":[]}""");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.False(healthy);
    }

    /// <summary>
    /// 嵌套里出现 healthy、顶层却不是：必须按顶层判。
    /// </summary>
    /// <remarks>
    /// 这是对"全文搜关键字"那版实现的回归保护：<c>/health</c> 的 <c>capabilities</c> 每一项也带 status，
    /// 全文搜会把嵌套值当成整体结论。当前枚举值不含 healthy，所以线上没被触发过，但语义必须固定住。
    /// </remarks>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsFalse_WhenOnlyNestedStatusIsHealthy()
    {
        await using var server = new StubHttpServer(
            200,
            """{"status":"starting","capabilities":[{"name":"存储","status":"healthy","detail":"x"}]}""");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.False(healthy);
    }

    /// <summary>HTTP 非 2xx（这里模拟 503）一律不算就绪，哪怕 body 写着 healthy。</summary>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsFalse_OnNonSuccessStatus()
    {
        await using var server = new StubHttpServer(503, """{"status":"healthy"}""");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.False(healthy);
    }

    /// <summary>拿到 HTML（错误页、被代理接管）时不能当后端：解析失败即 false。</summary>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsFalse_OnNonJsonBody()
    {
        await using var server = new StubHttpServer(200, "<html><body>status: healthy</body></html>", "text/html");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.False(healthy);
    }

    /// <summary>JSON 里根本没有顶层 status 字段：false。</summary>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsFalse_WhenStatusMissing()
    {
        await using var server = new StubHttpServer(200, """{"storageReady":true,"crawler":"Idle"}""");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.False(healthy);
    }

    /// <summary>端口没人听：连接异常被吞掉，返回 false 而不是把启动链炸掉。</summary>
    [Fact]
    public async Task IsBackendHealthyAsync_ReturnsFalse_WhenNothingListens()
    {
        var port = ReserveThenReleasePort();

        var healthy = await BackendProbe.IsBackendHealthyAsync(port, NewClient(), CancellationToken.None);

        Assert.False(healthy);
    }

    /// <summary>status 的大小写不敏感（沿用旧实现语义，避免升级后端时把壳卡在超时上）。</summary>
    [Fact]
    public async Task IsBackendHealthyAsync_IsCaseInsensitiveOnStatus()
    {
        await using var server = new StubHttpServer(200, """{"status":"Healthy"}""");

        var healthy = await BackendProbe.IsBackendHealthyAsync(server.Port, NewClient(), CancellationToken.None);

        Assert.True(healthy);
    }

    /// <summary>
    /// 连接挂起时按 timeout 收手，而不是等 TCP 自己的默认超时（Windows 上约 21 秒）。
    /// </summary>
    /// <remarks>
    /// <para>构造方式：监听队列只留 1 个位置（<c>Start(backlog: 1)</c>），随后发起一批不读不关的连接把队列塞满，
    /// 之后再 connect 就排不进去——这正是"连得慢"的最小复现。</para>
    /// <para>断言取的是**耗时上界**：队列要塞不满（不同系统的 SYN 队列策略不一样），这条就退化成
    /// "连得上、也很快"；只要耗时不到秒级，就说明没有掉进 TCP 默认超时。</para>
    /// </remarks>
    [Fact]
    public async Task IsPortListeningAsync_HonoursTimeout_WhenConnectStalls()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(backlog: 1);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var holders = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port, CancellationToken.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None);
                }
                catch
                {
                    client.Dispose();
                    continue;
                }

                // 不读不关：占住队列位置
                holders.Add(client);
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var listening = await BackendProbe.IsPortListeningAsync(
                port,
                TimeSpan.FromMilliseconds(250),
                CancellationToken.None);
            stopwatch.Stop();

            this._output.WriteLine(
                $"占位连接 {holders.Count}/8 个，probe 结果 {listening}，耗时 {stopwatch.ElapsedMilliseconds} ms");

            if (holders.Count >= 1)
            {
                // 队列真的被塞满了：这时 probe 必须按 timeout 收手、并如实回答"连不上"
                Assert.False(listening);
                Assert.InRange(stopwatch.ElapsedMilliseconds, 200, 2000);
            }

            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(5),
                $"探测耗时 {stopwatch.ElapsedMilliseconds} ms（占位连接 {holders.Count} 个、结果 {listening}）：250 ms 上限没生效");
        }
        finally
        {
            foreach (var holder in holders)
            {
                holder.Dispose();
            }

            listener.Stop();
            listener.Dispose();
        }
    }

    private static HttpClient NewClient() => new() { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>占一个端口后立刻释放，拿到一个"刚腾出来、必定没人听"的端口号。</summary>
    private static int ReserveThenReleasePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>只应答一次的本机假后端。</summary>
    private sealed class StubHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _response;
        private readonly Task _serveTask;

        public StubHttpServer(int statusCode, string body, string contentType = "application/json; charset=utf-8")
        {
            _response = BuildResponse(statusCode, body, contentType);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _serveTask = this.ServeOnceAsync();
        }

        public int Port => ((IPEndPoint)this._listener.LocalEndpoint).Port;

        public async ValueTask DisposeAsync()
        {
            try
            {
                this._listener.Stop();
            }
            catch (SocketException)
            {
                // 已经停了
            }

            try
            {
                await this._serveTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // 客户端提前断开（探测用例只连一下就走）：收尾时不必当失败
            }

            this._listener.Dispose();
        }

        private static byte[] BuildResponse(int statusCode, string body, string contentType)
        {
            var payload = Encoding.UTF8.GetBytes(body);
            var reason = statusCode switch
            {
                200 => "OK",
                503 => "Service Unavailable",
                _ => "Status",
            };

            var header = $"HTTP/1.1 {statusCode} {reason}\r\n"
                + $"Content-Type: {contentType}\r\n"
                + $"Content-Length: {payload.Length}\r\n"
                + "Connection: close\r\n"
                + "\r\n";

            return [.. Encoding.ASCII.GetBytes(header), .. payload];
        }

        private async Task ServeOnceAsync()
        {
            using var client = await this._listener.AcceptTcpClientAsync().ConfigureAwait(false);
            using var stream = client.GetStream();

            // 读请求头到空行为止；探测请求很小，64KB 上限只是防御
            var buffer = new byte[4096];
            var header = new StringBuilder();
            while (!header.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                header.Append(Encoding.ASCII.GetString(buffer, 0, read));
                if (header.Length > 64 * 1024)
                {
                    break;
                }
            }

            await stream.WriteAsync(this._response).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
    }
}
