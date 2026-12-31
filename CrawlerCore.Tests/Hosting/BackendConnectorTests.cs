// <copyright file="BackendConnectorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Hosting;

using CrawlerFramework.CrawlerCore.Hosting;
using Xunit;

/// <summary>
/// 桌面壳"保证有一个可用后端"的编排规则：先复用、再判占用、最后拉起并等就绪。
/// </summary>
/// <remarks>
/// <para>这四条分支（候选循环 / 端口被占 / 超时 / 进程提前退出）以前长在 <c>net9.0-windows</c> 的壳里，
/// 只能靠真机撞：要么手动占一个端口，要么真的等 120 秒。编排搬到 <see cref="BackendConnector"/> 后，
/// 时钟与延迟都是注入的，120 秒可以在毫秒内走完。</para>
/// </remarks>
public sealed class BackendConnectorTests
{
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(700);

    /// <summary>候选里只要有一个健康就复用它，且不再自己拉起后端。</summary>
    [Fact]
    public async Task EnsureAsync_ReusesHealthyCandidate()
    {
        var started = 0;
        var connector = NewConnector(
            candidates: [5180, 5000, 8899],
            preferredPort: 5180,
            isPortListening: (port, _) => Task.FromResult(port == 8899),
            isBackendHealthy: (port, _) => Task.FromResult(port == 8899),
            startBackend: port =>
            {
                started++;
                return new FakeProcess();
            });

        var result = await connector.EnsureAsync(null, null, CancellationToken.None);

        Assert.Equal(8899, result.Port);
        Assert.False(result.StartedByShell);
        Assert.Equal(0, started);
        Assert.Contains("已连接", result.Message, StringComparison.Ordinal);
    }

    /// <summary>按候选顺序取第一个健康的：靠前的先赢。</summary>
    [Fact]
    public async Task EnsureAsync_ReusesFirstHealthyCandidateInOrder()
    {
        var connector = NewConnector(
            candidates: [5180, 5000, 8899],
            preferredPort: 5180,
            isPortListening: (_, _) => Task.FromResult(true),
            isBackendHealthy: (port, _) => Task.FromResult(port is 5180 or 5000),
            startBackend: _ => new FakeProcess());

        var result = await connector.EnsureAsync(null, null, CancellationToken.None);

        Assert.Equal(5180, result.Port);
    }

    /// <summary>
    /// 预检为 false 的候选不发给它 HTTP 请求。
    /// </summary>
    /// <remarks>
    /// 这条钉的是"静默丢包端口不该拖慢启动"的机制：端口没人听（或丢包不回 RST）时，
    /// HTTP 探活只能白等满超时。第 131 项在这台机器上量过——5000 端口一次 HTTP 探活 2.1 秒。
    /// 换成任何机器都成立，因为它断言的是"没发请求"，不是"某个端口很慢"。
    /// </remarks>
    [Fact]
    public async Task EnsureAsync_DoesNotProbeHttp_WhenPortPrecheckFails()
    {
        var healthProbes = 0;
        var started = 0;
        var connector = NewConnector(
            candidates: [5180, 5000, 8899],
            preferredPort: 5180,
            isPortListening: (_, _) => Task.FromResult(false),
            isBackendHealthy: (_, _) =>
            {
                healthProbes++;
                return Task.FromResult(false);
            },
            startBackend: port =>
            {
                started++;
                return new FakeProcess();
            },
            // 拉起之后一次就健康，让用例停在这里
            startHealthyAfterLaunch: true);

        var result = await connector.EnsureAsync(null, null, CancellationToken.None);

        Assert.Equal(1, started);
        Assert.True(result.StartedByShell);

        // 三个候选一次 HTTP 都没发出去；就绪检查也走的是"拉起后立刻健康"的包装
        Assert.Equal(0, healthProbes);
    }

    /// <summary>偏好端口被别的程序占着：报错，不要硬启（硬启只会得到 "address already in use"）。</summary>
    [Fact]
    public async Task EnsureAsync_Throws_WhenPreferredPortTakenByForeigner()
    {
        var started = 0;
        var connector = NewConnector(
            candidates: [5180],
            preferredPort: 5180,
            isPortListening: (port, _) => Task.FromResult(port == 5180),
            isBackendHealthy: (_, _) => Task.FromResult(false),
            startBackend: port =>
            {
                started++;
                return new FakeProcess();
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connector.EnsureAsync(null, null, CancellationToken.None));

        Assert.Contains("已被占用", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, started);
    }

    /// <summary>
    /// 拉起后一直不就绪 → 超时；120 秒由假时钟走完，不真等。
    /// </summary>
    [Fact]
    public async Task EnsureAsync_ThrowsTimeout_WhenBackendNeverBecomesHealthy()
    {
        var now = DateTimeOffset.UnixEpoch;
        var delays = 0;
        var connector = new BackendConnector(
            [5180],
            5180,
            isPortListening: (_, _) => Task.FromResult(false),
            isBackendHealthy: (_, _) => Task.FromResult(false),
            startBackend: (_, _) => Task.FromResult<IBackendProcessHandle>(new FakeProcess()),
            healthTimeout: HealthTimeout,
            pollInterval: PollInterval,
            utcNow: () => now,
            delay: (interval, _) =>
            {
                delays++;
                now = now.Add(interval);
                return Task.CompletedTask;
            });

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => connector.EnsureAsync(null, "日志见 D:\\logs。", CancellationToken.None));

        Assert.Contains("120 秒", ex.Message, StringComparison.Ordinal);
        Assert.Contains("日志见", ex.Message, StringComparison.Ordinal);

        // 120s / 700ms ≈ 171 轮：既证明循环真在推进假时钟，也证明它没死循环
        Assert.InRange(delays, 170, 173);
    }

    /// <summary>后端拉起后自己退了：报出退出码，别让用户对着"就绪中"干等两分钟。</summary>
    [Fact]
    public async Task EnsureAsync_Throws_WhenBackendExitsEarly()
    {
        var connector = NewConnector(
            candidates: [5180],
            preferredPort: 5180,
            isPortListening: (_, _) => Task.FromResult(false),
            isBackendHealthy: (_, _) => Task.FromResult(false),
            startBackend: _ => new FakeProcess(hasExited: true, exitCode: 3));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connector.EnsureAsync(null, null, CancellationToken.None));

        Assert.Contains("退出码 3", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>拉起成功后后端就绪：结论是"本壳拉起的"，关壳时会带走。</summary>
    [Fact]
    public async Task EnsureAsync_ReportsStartedByShell_WhenItLaunchesOne()
    {
        var connector = NewConnector(
            candidates: [5180],
            preferredPort: 5180,
            isPortListening: (_, _) => Task.FromResult(false),
            isBackendHealthy: (_, _) => Task.FromResult(false),
            startBackend: _ => new FakeProcess(),
            startHealthyAfterLaunch: true);

        var result = await connector.EnsureAsync(null, null, CancellationToken.None);

        Assert.Equal(5180, result.Port);
        Assert.True(result.StartedByShell);
        Assert.Contains("已就绪", result.Message, StringComparison.Ordinal);
    }

    /// <summary>进度文案要在拉起之前报出去（覆盖层靠它显示"正在启动本地服务…"）。</summary>
    [Fact]
    public async Task EnsureAsync_ReportsProgress_BeforeLaunching()
    {
        var messages = new List<string>();
        var reportedBeforeLaunch = false;
        var connector = NewConnector(
            candidates: [5180],
            preferredPort: 5180,
            isPortListening: (_, _) => Task.FromResult(false),
            isBackendHealthy: (_, _) => Task.FromResult(false),
            startBackend: _ =>
            {
                reportedBeforeLaunch = messages.Count > 0;
                return new FakeProcess();
            },
            startHealthyAfterLaunch: true);

        await connector.EnsureAsync(new SyncProgress(messages.Add), null, CancellationToken.None);

        Assert.True(reportedBeforeLaunch);
        Assert.Contains(messages, m => m.Contains("正在启动本地服务", StringComparison.Ordinal));
    }

    private static BackendConnector NewConnector(
        int[] candidates,
        int preferredPort,
        Func<int, CancellationToken, Task<bool>> isPortListening,
        Func<int, CancellationToken, Task<bool>> isBackendHealthy,
        Func<int, IBackendProcessHandle> startBackend,
        bool startHealthyAfterLaunch = false)
    {
        var launched = 0;

        return new BackendConnector(
            candidates,
            preferredPort,
            isPortListening,
            // 拉起之后立刻健康的场景，用这层包装表达：省得每条用例都自己拼时钟与轮次
            (port, token) => startHealthyAfterLaunch && launched > 0
                ? Task.FromResult(true)
                : isBackendHealthy(port, token),
            (port, _) =>
            {
                launched++;
                return Task.FromResult(startBackend(port));
            },
            HealthTimeout,
            PollInterval,
            () => DateTimeOffset.UnixEpoch,
            (_, _) => Task.CompletedTask);
    }

    /// <summary>同步的 IProgress 实现（Progress&lt;T&gt; 会切到同步上下文，测试里不可控）。</summary>
    private sealed class SyncProgress : IProgress<string>
    {
        private readonly Action<string> _onReport;

        public SyncProgress(Action<string> onReport) => _onReport = onReport;

        public void Report(string value) => _onReport(value);
    }

    /// <summary>假进程句柄：只需要回答"还在不在""退出码多少"。</summary>
    private sealed class FakeProcess : IBackendProcessHandle
    {
        public FakeProcess(bool hasExited = false, int exitCode = 0)
        {
            this.HasExited = hasExited;
            this.ExitCode = exitCode;
        }

        public bool HasExited { get; }

        public int ExitCode { get; }
    }
}
