// <copyright file="ProxyHealthTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Services;

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CrawlerFramework.CrawlerCore.Tests.Downloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Xunit;

/// <summary>
/// 代理健康巡检：<c>testIntervalMinutes</c> 到底跑不跑、探测口径不污染流量计数、禁用的代理能不能复活。
/// </summary>
public sealed class ProxyHealthTests
{
    /// <summary>
    /// 代理没启用时巡检必须不跑，并且要说清原因（不是静默什么都不做）.
    /// </summary>
    [Fact]
    public void Configure_ProxyDisabled_StaysOffWithReason()
    {
        var monitor = new ProxyHealthMonitor(new ProxyManager(null));

        monitor.Configure(proxyEnabled: false, testUrl: "http://127.0.0.1:1/ping", intervalMinutes: 30, timeoutSeconds: 5);

        Assert.False(monitor.Enabled);
        Assert.Equal(TimeSpan.Zero, monitor.Interval);
        Assert.Contains("代理未启用", monitor.SkipReason);
    }

    /// <summary>
    /// 间隔写成 0 就是"关掉"，不能被"非法即默认 30"偷偷打开.
    /// </summary>
    [Fact]
    public void Configure_ZeroInterval_DisablesWithReason()
    {
        var monitor = new ProxyHealthMonitor(new ProxyManager(null));

        monitor.Configure(proxyEnabled: true, testUrl: "http://127.0.0.1:1/ping", intervalMinutes: 0, timeoutSeconds: 5);

        Assert.False(monitor.Enabled);
        Assert.Contains("testIntervalMinutes", monitor.SkipReason);
    }

    /// <summary>
    /// 没有探测 URL 时不跑：宁可不动，也不内置一个"国内永远失败"的默认地址把好代理判成坏代理.
    /// </summary>
    [Fact]
    public void Configure_EmptyTestUrl_DisablesWithReason()
    {
        var monitor = new ProxyHealthMonitor(new ProxyManager(null));

        monitor.Configure(proxyEnabled: true, testUrl: "   ", intervalMinutes: 30, timeoutSeconds: 5);

        Assert.False(monitor.Enabled);
        Assert.Contains("testUrl", monitor.SkipReason);
    }

    /// <summary>
    /// 间隔被 clamp 到 1~1440 分钟；超时被 clamp 到 1~120 秒.
    /// </summary>
    [Fact]
    public void Configure_ClampsIntervalAndTimeout()
    {
        var monitor = new ProxyHealthMonitor(new ProxyManager(null));

        monitor.Configure(proxyEnabled: true, testUrl: "http://127.0.0.1:1/ping", intervalMinutes: 99999, timeoutSeconds: 0);
        Assert.True(monitor.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(ProxyHealthMonitor.MaxIntervalMinutes), monitor.Interval);
        Assert.Equal(8, monitor.TimeoutSeconds);

        monitor.Configure(proxyEnabled: true, testUrl: "http://127.0.0.1:1/ping", intervalMinutes: 30, timeoutSeconds: 9999);
        Assert.Equal(120, monitor.TimeoutSeconds);
    }

    /// <summary>
    /// 未启用时 RunOnce 直接返回 null，且一次请求都不发.
    /// </summary>
    [Fact]
    public async Task RunOnce_WhenDisabled_ReturnsNullAndSendsNothing()
    {
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("ok"), "text/plain");
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{proxy.Port}");
        var monitor = new ProxyHealthMonitor(manager);
        monitor.Configure(proxyEnabled: false, testUrl: proxy.Url, intervalMinutes: 30, timeoutSeconds: 2);

        var report = await monitor.RunOnceAsync();

        Assert.Null(report);
        Assert.Empty(proxy.Requests);
        Assert.Equal(0, monitor.RunCount);
    }

    /// <summary>
    /// 探测成功：记探测状态与延迟样本，但流量计数保持不变（探测不是抓取）.
    /// </summary>
    [Fact]
    public async Task RunOnce_WorkingProxy_RecordsProbeWithoutTouchingTrafficCounters()
    {
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("ok"), "text/plain");
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{proxy.Port}");
        var monitor = CreateEnabledMonitor(manager, proxy.Url);

        var report = await monitor.RunOnceAsync();

        Assert.NotNull(report);
        Assert.Equal(1, report!.Total);
        Assert.Equal(1, report.Working);
        Assert.Equal(0, report.Revived);

        var entry = Assert.Single(manager.GetAllProxies());
        Assert.Equal(0, entry.SuccessCount);
        Assert.Equal(0, entry.FailCount);
        Assert.True(entry.LastProbeSuccess);
        Assert.NotEqual(DateTime.MinValue, entry.LastProbeAt);
        Assert.Equal(0, entry.ProbeFailCount);
        Assert.Equal(1, entry.LatencySamples);

        Assert.Equal(1, monitor.RunCount);
        Assert.NotNull(monitor.LastRunAt);
        Assert.NotNull(monitor.LastReport);
        Assert.Equal(string.Empty, monitor.SkipReason);
    }

    /// <summary>
    /// 被自动禁用的代理探测成功后要复活：IsEnabled 翻回 true，且失败窗口清零.
    /// </summary>
    /// <remarks>
    /// 失败窗口必须清：自动禁用条件是 FailCount&gt;=5 且成功率&lt;0.2，只翻 IsEnabled 的话，
    /// 复活后第一次失败会立刻再被禁用，复活等于装饰。
    /// </remarks>
    [Fact]
    public async Task RunOnce_DisabledProxyIsRevivedAfterSuccessfulProbe()
    {
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("ok"), "text/plain");
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{proxy.Port}");

        var entry = Assert.Single(manager.GetAllProxies());
        for (var i = 0; i < 5; i++)
        {
            manager.RecordFailure(entry, "boom");
        }

        Assert.False(entry.IsEnabled);

        var monitor = CreateEnabledMonitor(manager, proxy.Url);
        var report = await monitor.RunOnceAsync();

        Assert.NotNull(report);
        Assert.Equal(1, report!.Revived);
        Assert.True(entry.IsEnabled);
        Assert.Equal(1, entry.ReviveCount);
        Assert.Equal(0, entry.FailCount);
        Assert.Equal(0, entry.ProbeFailCount);
        Assert.True(report.Probes[0].WasDisabled);
        Assert.True(report.Probes[0].Revived);
    }

    /// <summary>
    /// 还活着的代理探测失败：不因一次探测失败就禁用（禁用仍由真实抓取的失败率决定），只记探测失败.
    /// </summary>
    [Fact]
    public async Task RunOnce_DeadProxy_StaysEnabledButCountsProbeFailures()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{GetClosedPort()}");
        var monitor = CreateEnabledMonitor(manager, "http://127.0.0.1:1/ping");

        var report = await monitor.RunOnceAsync();

        Assert.NotNull(report);
        Assert.Equal(0, report!.Working);

        var entry = Assert.Single(manager.GetAllProxies());
        Assert.True(entry.IsEnabled);
        Assert.False(entry.LastProbeSuccess);
        Assert.Equal(1, entry.ProbeFailCount);
        Assert.NotEmpty(entry.LastProbeError);
        Assert.Equal(0, entry.FailCount);
    }

    /// <summary>
    /// 探测超时要报成"超时"，而不是抛 HttpClient 的原始英文；也不能把好代理误判成"活着".
    /// </summary>
    [Fact]
    public async Task Probe_TimedOut_ReportsFriendlyTimeoutMessage()
    {
        using var silent = new SilentTcpServer();
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{silent.Port}");

        var result = await manager.ProbeAsync(Assert.Single(manager.GetAllProxies()), "http://127.0.0.1:1/ping", timeoutSeconds: 1);

        Assert.False(result.Success);
        Assert.Contains("超时", result.Error);
    }

    /// <summary>
    /// 已禁用且仍不可用：保持禁用，不复活，并计进 StillDisabled（这数字是"这个池子有多烂"的证据）.
    /// </summary>
    [Fact]
    public async Task RunOnce_DisabledAndStillDead_IsNotRevived()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{GetClosedPort()}");
        var entry = Assert.Single(manager.GetAllProxies());
        manager.DisableProxy(entry);

        var monitor = CreateEnabledMonitor(manager, "http://127.0.0.1:1/ping");
        var report = await monitor.RunOnceAsync();

        Assert.NotNull(report);
        Assert.Equal(0, report!.Revived);
        Assert.Equal(1, report.StillDisabled);
        Assert.False(entry.IsEnabled);
        Assert.True(entry.ProbeFailCount >= 1);
    }

    /// <summary>
    /// 代理列表为空时如实说"列表为空"，不去打一个空轮次.
    /// </summary>
    [Fact]
    public async Task RunOnce_EmptyProxyList_SkipsWithReason()
    {
        var manager = new ProxyManager(null);
        var monitor = CreateEnabledMonitor(manager, "http://127.0.0.1:1/ping");

        var report = await monitor.RunOnceAsync();

        Assert.Null(report);
        Assert.Contains("代理列表为空", monitor.SkipReason);
        Assert.Equal(0, monitor.RunCount);
    }

    /// <summary>
    /// 已取消的令牌要真的取消，不能吞掉当成"跳过".
    /// </summary>
    [Fact]
    public async Task RunOnce_PreCancelledToken_Throws()
    {
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("ok"), "text/plain");
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{proxy.Port}");
        var monitor = CreateEnabledMonitor(manager, proxy.Url);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.RunOnceAsync(cts.Token));
    }

    /// <summary>
    /// 手动探测（POST /proxies/test）也要进巡检历史，否则 /status 里显示的还是几小时前那轮.
    /// </summary>
    [Fact]
    public void NoteReport_UpdatesHistory()
    {
        var monitor = new ProxyHealthMonitor(new ProxyManager(null));
        var report = new ProxyHealthReport
        {
            StartedAt = new DateTime(2026, 12, 23, 8, 0, 0, DateTimeKind.Utc),
            DurationMs = 12.5,
            TestUrl = "http://127.0.0.1:1/ping",
            Probes = [],
        };

        monitor.NoteReport(report);

        Assert.Equal(1, monitor.RunCount);
        Assert.Same(report, monitor.LastReport);
        Assert.Equal(12.5, monitor.LastDurationMs);
        Assert.Equal(report.StartedAt, monitor.LastRunAt);
    }

    /// <summary>
    /// 巡检间隔从配置里读出来；写 0 必须原样保留成 0（不是"非法即 30"）.
    /// </summary>
    /// <param name="interval">配置值.</param>
    /// <param name="expected">期望值.</param>
    [Theory]
    [InlineData("15", 15)]
    [InlineData("0", 0)]
    [InlineData("-5", -5)]
    [InlineData("abc", 30)]
    public void Binder_ReadsTestIntervalMinutes(string interval, int expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["crawlerConfig:Proxy:enabled"] = "true",
            ["crawlerConfig:Proxy:testIntervalMinutes"] = interval,
        }).Build();

        var options = ProxyOptionsBinder.Read(configuration.GetSection("crawlerConfig:Proxy"));

        Assert.NotNull(options);
        Assert.Equal(expected, options.TestIntervalMinutes);
    }

    /// <summary>
    /// 地址没变时不能重建池子：重建会清掉成功/失败计数与延迟样本，坏代理就永远禁不掉.
    /// </summary>
    [Fact]
    public void ApplyToManager_SameList_KeepsCounters()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://127.0.0.1:8080");
        var entry = Assert.Single(manager.GetAllProxies());
        manager.RecordSuccess(entry, 42);
        manager.RecordFailure(entry, "x");

        var options = new ProxyOptions { Enabled = true, ProxyUrls = ["http://127.0.0.1:8080"] };
        var count = ProxyOptionsBinder.ApplyToManager(manager, options);

        Assert.Equal(1, count);
        Assert.Same(entry, Assert.Single(manager.GetAllProxies()));
        Assert.Equal(1, entry.SuccessCount);
        Assert.Equal(1, entry.FailCount);
        Assert.Equal(42d, entry.AverageLatencyMs, 3);
        Assert.True(manager.ProxyUsageEnabled);
        Assert.False(manager.AllowDirectFallback);
    }

    /// <summary>
    /// 地址变了才重建；策略与"不可用时是否直连"每次都要同步.
    /// </summary>
    [Fact]
    public void ApplyToManager_ChangedList_RebuildsAndSyncsPolicy()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://127.0.0.1:8080");

        var options = new ProxyOptions
        {
            Enabled = true,
            ProxyUrls = ["http://127.0.0.1:9090"],
            RotationStrategy = ProxyRotationStrategy.Sticky,
            AllowDirectFallback = true,
        };
        var count = ProxyOptionsBinder.ApplyToManager(manager, options);

        Assert.Equal(1, count);
        Assert.Equal("9090", Assert.Single(manager.GetAllProxies()).Port.ToString());
        Assert.Equal(ProxySelectionStrategy.Sticky, manager.Strategy);
        Assert.True(manager.AllowDirectFallback);
    }

    /// <summary>
    /// 配置节缺失时不动池子（ApplyToManager(null) 是合法调用）.
    /// </summary>
    [Fact]
    public void ApplyToManager_NullOptions_LeavesPoolIntact()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://127.0.0.1:8080");

        var count = ProxyOptionsBinder.ApplyToManager(manager, null);

        Assert.Equal(1, count);
        Assert.Single(manager.GetAllProxies());
    }

    /// <summary>
    /// 枚举写名字（"byLatency"）必须能读：没有转换器时整份配置反序列化失败，
    /// 配置接口随即退回默认值——文件里配着代理，接口却说没配.
    /// </summary>
    [Fact]
    public void ProxyRotationStrategy_ReadsStringName()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var parsed = JsonSerializer.Deserialize<ProxyConfig>("""{"rotationStrategy":"byLatency"}""", options);

        Assert.Equal(ProxyRotationStrategy.ByLatency, parsed!.RotationStrategy);
    }

    /// <summary>
    /// 老写法（数字）继续能读，不能因为"支持字符串"把现存配置文件读挂.
    /// </summary>
    [Fact]
    public void ProxyRotationStrategy_ReadsNumber()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var parsed = JsonSerializer.Deserialize<ProxyConfig>("""{"rotationStrategy":3}""", options);

        Assert.Equal(ProxyRotationStrategy.Sticky, parsed!.RotationStrategy);
    }

    /// <summary>
    /// 写错的名字/越界数字降级成默认，不抛：与 ProxyOptionsBinder 的读取口径一致.
    /// </summary>
    /// <param name="json">配置片段.</param>
    [Theory]
    [InlineData("""{"rotationStrategy":"byLatancy"}""")]
    [InlineData("""{"rotationStrategy":99}""")]
    [InlineData("""{"rotationStrategy":null}""")]
    public void ProxyRotationStrategy_UnknownValueFallsBackToDefault(string json)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var parsed = JsonSerializer.Deserialize<ProxyConfig>(json, options);

        Assert.Equal(ProxyRotationStrategy.RoundRobin, parsed!.RotationStrategy);
    }

    /// <summary>
    /// 写仍然输出数字：GET /api/config 的契约是数字（前端下拉框按数字取值），不能顺手改成字符串.
    /// </summary>
    [Fact]
    public void ProxyRotationStrategy_WritesNumberToKeepApiContract()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var json = JsonSerializer.Serialize(new ProxyConfig { RotationStrategy = ProxyRotationStrategy.Sticky }, options);

        Assert.Contains("\"rotationStrategy\":3", json);
    }

    private static ProxyHealthMonitor CreateEnabledMonitor(ProxyManager manager, string testUrl)    {
        var monitor = new ProxyHealthMonitor(manager);
        monitor.Configure(proxyEnabled: true, testUrl: testUrl, intervalMinutes: 30, timeoutSeconds: 2);
        Assert.True(monitor.Enabled);
        return monitor;
    }

    /// <summary>
    /// 拿一个已经关闭的端口：连上去会立刻被拒，用来模拟"代理彻底死了".
    /// </summary>
    private static int GetClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// 只接受连接、永不回包：用来把"探测超时"这条路径钉住（连接被拒是另一条路径）.
    /// </summary>
    private sealed class SilentTcpServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly List<TcpClient> clients = [];
        private readonly CancellationTokenSource cts = new();

        public SilentTcpServer()
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            _ = Task.Run(this.AcceptLoopAsync);
        }

        public int Port { get; }

        public void Dispose()
        {
            this.cts.Cancel();
            this.listener.Stop();
            foreach (var client in this.clients)
            {
                client.Dispose();
            }

            this.cts.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!this.cts.IsCancellationRequested)
            {
                try
                {
                    var client = await this.listener.AcceptTcpClientAsync(this.cts.Token);
                    lock (this.clients)
                    {
                        this.clients.Add(client);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }
            }
        }
    }
}
