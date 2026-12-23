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
    /// 这里把门槛压到 1 轮，专门测"复活动作本身"；门槛 &gt;1 的迟滞行为见
    /// <see cref="RunOnce_DisabledProxyNeedsConsecutiveSuccessesBeforeRevive"/>。
    /// </remarks>
    [Fact]
    public async Task RunOnce_DisabledProxyIsRevivedAfterSuccessfulProbe()
    {
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("ok"), "text/plain");
        var manager = new ProxyManager(null) { ReviveAfterSuccesses = 1 };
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
    /// 迟滞：默认要连续 2 轮探测成功才回池；只成功 1 轮时保持禁用并计进 PendingRevive.
    /// </summary>
    /// <remarks>
    /// 这条是本轮的核心断言。没有迟滞时，"时好时坏"的代理会按巡检间隔稳定上下线：
    /// 复活→几个请求→又被禁用→下一轮又复活，日志刷满、成功率来回跳，运维看到的是一池子"看起来可用"的代理。
    /// </remarks>
    [Fact]
    public async Task RunOnce_DisabledProxyNeedsConsecutiveSuccessesBeforeRevive()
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
        Assert.Equal(ProxyManager.DefaultReviveSuccesses, manager.ReviveAfterSuccesses);

        var monitor = CreateEnabledMonitor(manager, proxy.Url);

        var first = await monitor.RunOnceAsync();

        Assert.NotNull(first);
        Assert.Equal(1, first!.Working);
        Assert.Equal(0, first.Revived);
        Assert.Equal(1, first.PendingRevive);
        Assert.Equal(1, first.StillDisabled);
        Assert.False(entry.IsEnabled);
        Assert.Equal(1, entry.ProbeSuccessStreak);
        Assert.Equal(2, entry.ReviveRequiredSuccesses);
        Assert.Equal(1, first.Probes[0].SuccessStreak);
        Assert.Equal(2, first.Probes[0].RequiredSuccesses);

        var second = await monitor.RunOnceAsync();

        Assert.NotNull(second);
        Assert.Equal(1, second!.Revived);
        Assert.Equal(0, second.PendingRevive);
        Assert.True(entry.IsEnabled);
        Assert.Equal(1, entry.ReviveCount);

        // 复活后连胜清零：下一轮的成败要重新从零开始算，不能接着上一段连胜
        Assert.Equal(0, entry.ProbeSuccessStreak);
    }

    /// <summary>
    /// 连胜被任何一次失败打断就重新计数：成功—失败—成功 只算 1 轮，不够回池.
    /// </summary>
    /// <remarks>
    /// 失败必须真的从代理上失败：把探测目标换成一个关掉的端口是**没用**的——
    /// 探测请求是发给代理的绝对 URI，代理还活着就照样回 200，探测会被判成功（本轮踩过一次）。
    /// 所以这里用可开关的假代理，让"代理本身不可达"来制造失败。
    /// </remarks>
    [Fact]
    public async Task Probe_FailureResetsSuccessStreak()
    {
        await using var proxy = new SwitchableTcpProxy();
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{proxy.Port}");
        var entry = Assert.Single(manager.GetAllProxies());
        manager.DisableProxy(entry);

        await manager.ProbeAsync(entry, SwitchableTcpProxy.TestUrl, timeoutSeconds: 2);
        Assert.Equal(1, entry.ProbeSuccessStreak);

        proxy.Up = false;
        var failed = await manager.ProbeAsync(entry, SwitchableTcpProxy.TestUrl, timeoutSeconds: 2);
        Assert.False(failed.Success);
        Assert.Equal(0, entry.ProbeSuccessStreak);
        Assert.False(entry.IsEnabled);

        proxy.Up = true;
        var result = await manager.ProbeAsync(entry, SwitchableTcpProxy.TestUrl, timeoutSeconds: 2);
        Assert.True(result.Success);
        Assert.False(result.Revived);
        Assert.Equal(1, result.SuccessStreak);
        Assert.False(entry.IsEnabled);
    }

    /// <summary>
    /// 代理健康跑了很久之后被流量打到禁用：那时攒的连胜不能算数，必须从禁用之后重新数.
    /// </summary>
    /// <remarks>
    /// 不清零的话迟滞等于没做：历史连胜早就超过门槛，禁用后第一轮探测一成功就立刻复活。
    /// </remarks>
    [Fact]
    public async Task RecordFailure_DisablingProxyResetsSuccessStreak()
    {
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("ok"), "text/plain");
        var manager = new ProxyManager(null);
        manager.AddProxyFromString($"http://127.0.0.1:{proxy.Port}");
        var entry = Assert.Single(manager.GetAllProxies());

        for (var i = 0; i < 3; i++)
        {
            await manager.ProbeAsync(entry, proxy.Url, timeoutSeconds: 2);
        }

        Assert.Equal(3, entry.ProbeSuccessStreak);
        Assert.True(entry.IsEnabled);

        for (var i = 0; i < 5; i++)
        {
            manager.RecordFailure(entry, "boom");
        }

        Assert.False(entry.IsEnabled);
        Assert.Equal(0, entry.ProbeSuccessStreak);

        var result = await manager.ProbeAsync(entry, proxy.Url, timeoutSeconds: 2);
        Assert.False(result.Revived);
        Assert.False(entry.IsEnabled);
    }

    /// <summary>
    /// 越复活越难复活：门槛 = 基础值 + 已复活次数，封顶 5；反复上下线的代理最终会被留在池外.
    /// </summary>
    [Fact]
    public async Task ReviveRequirement_GrowsWithReviveCountAndCapsAtMax()
    {
        await using var proxy = new MiniHttpServer(Encoding.UTF8.GetBytes("ok"), "text/plain");
        var manager = new ProxyManager(null) { ReviveAfterSuccesses = 1 };
        manager.AddProxyFromString($"http://127.0.0.1:{proxy.Port}");
        var entry = Assert.Single(manager.GetAllProxies());

        var requiredPerCycle = new List<int>();
        for (var cycle = 0; cycle < 6; cycle++)
        {
            manager.DisableProxy(entry);
            requiredPerCycle.Add(manager.ReviveRequirement(entry));

            var successes = 0;
            ProxyProbeResult? last = null;
            while (!entry.IsEnabled && successes < ProxyManager.MaxReviveSuccesses + 1)
            {
                last = await manager.ProbeAsync(entry, proxy.Url, timeoutSeconds: 2);
                successes++;
            }

            Assert.True(entry.IsEnabled);
            Assert.NotNull(last);
            Assert.Equal(requiredPerCycle[cycle], successes);
        }

        Assert.Equal([1, 2, 3, 4, 5, 5], requiredPerCycle);
        Assert.Equal(6, entry.ReviveCount);
    }

    /// <summary>
    /// 复活门槛从配置读出来：0/负数按 1 处理，超过上限按 5，写错回落默认 2.
    /// </summary>
    /// <param name="raw">配置值.</param>
    /// <param name="expected">期望值.</param>
    [Theory]
    [InlineData("1", 1)]
    [InlineData("3", 3)]
    [InlineData("0", 1)]
    [InlineData("-2", 1)]
    [InlineData("9", 5)]
    [InlineData("abc", 2)]
    [InlineData(null, 2)]
    public void Binder_ReadsReviveAfterSuccesses(string? raw, int expected)
    {
        var settings = new Dictionary<string, string?>
        {
            ["crawlerConfig:Proxy:enabled"] = "true",
        };
        if (raw != null)
        {
            settings["crawlerConfig:Proxy:reviveAfterSuccesses"] = raw;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var options = ProxyOptionsBinder.Read(configuration.GetSection("crawlerConfig:Proxy"));

        Assert.NotNull(options);
        Assert.Equal(expected, options.ReviveAfterSuccesses);
    }

    /// <summary>
    /// 配置里的门槛要同步到管理器；每轮巡检都读配置，所以必须幂等且不重建池子.
    /// </summary>
    [Fact]
    public void ApplyToManager_SyncsReviveThreshold()
    {
        var manager = new ProxyManager(null);
        manager.AddProxyFromString("http://127.0.0.1:8080");
        var entry = Assert.Single(manager.GetAllProxies());
        manager.RecordSuccess(entry, 10);

        var options = new ProxyOptions
        {
            Enabled = true,
            ProxyUrls = ["http://127.0.0.1:8080"],
            ReviveAfterSuccesses = 4,
        };
        ProxyOptionsBinder.ApplyToManager(manager, options);

        Assert.Equal(4, manager.ReviveAfterSuccesses);
        Assert.Same(entry, Assert.Single(manager.GetAllProxies()));
        Assert.Equal(1, entry.SuccessCount);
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
    /// 可开关的假代理：<c>Up=true</c> 时按 200 回包，<c>Up=false</c> 时立刻断开连接.
    /// </summary>
    /// <remarks>
    /// 需要它是因为"把探测目标指向一个关掉的端口"不能制造失败：HttpClient 走代理时
    /// 发给代理的是绝对 URI，代理活着就照样回 200，探测被记成成功。要测"探测失败"，
    /// 必须让**代理本身**不可用。
    /// </remarks>
    private sealed class SwitchableTcpProxy : IAsyncDisposable
    {
        public const string TestUrl = "http://127.0.0.1:1/ping";

        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;

        public SwitchableTcpProxy()
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            this.acceptLoop = Task.Run(this.AcceptLoopAsync);
        }

        public int Port { get; }

        public bool Up { get; set; } = true;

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
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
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

                    // 先把请求头读掉再决定：直接断开时对端会看到"连接被重置/对端关闭"
                    var buffer = new byte[1024];
                    _ = await stream.ReadAsync(buffer, this.cts.Token);

                    if (!this.Up)
                    {
                        return;
                    }

                    var response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray();
                    await stream.WriteAsync(response, this.cts.Token);
                    await stream.FlushAsync(this.cts.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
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
