using CrawlerFramework.CrawlerCore.Services;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Services;

/// <summary>
/// 钉住「配置改了不该等满旧周期」这条：分段等待要在取值一变就提前结束。
/// </summary>
public sealed class ConfigWatchDelayTests
{
    [Fact]
    public async Task NoChange_ReturnsAfterFullDelay()
    {
        var value = 30;
        var started = DateTime.UtcNow;

        var continueLoop = await ConfigWatchDelay.WaitAsync(
            TimeSpan.FromMilliseconds(120),
            value,
            () => value,
            TimeSpan.FromMilliseconds(20),
            CancellationToken.None);

        var elapsed = DateTime.UtcNow - started;
        Assert.True(continueLoop);
        Assert.True(elapsed >= TimeSpan.FromMilliseconds(100), $"应等满 delay，实际 {elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task ValueChanged_ReturnsEarly()
    {
        // 巡检间隔 30 → 1 分钟：总等待 10 秒，取值在 30ms 后变化，必须远早于 10 秒返回
        var value = 30;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var started = DateTime.UtcNow;

        var waiter = ConfigWatchDelay.WaitAsync(
            TimeSpan.FromSeconds(10),
            value,
            () => value,
            TimeSpan.FromMilliseconds(20),
            cts.Token);

        await Task.Delay(30);
        value = 1;

        var continueLoop = await waiter;
        var elapsed = DateTime.UtcNow - started;

        Assert.True(continueLoop);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"应在配置变化后立即返回，实际 {elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public async Task ChangedCallback_ReceivesOldAndNew()
    {
        var value = 30;
        (int Old, int New)? seen = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var waiter = ConfigWatchDelay.WaitAsync(
            TimeSpan.FromSeconds(10),
            value,
            () => value,
            TimeSpan.FromMilliseconds(20),
            cts.Token,
            (old, current) => seen = (old, current));

        await Task.Delay(30);
        value = 5;

        await waiter;

        Assert.NotNull(seen);
        Assert.Equal(30, seen!.Value.Old);
        Assert.Equal(5, seen.Value.New);
    }

    [Fact]
    public async Task Cancellation_ReturnsFalse()
    {
        var value = 30;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));

        var continueLoop = await ConfigWatchDelay.WaitAsync(
            TimeSpan.FromSeconds(10),
            value,
            () => value,
            TimeSpan.FromMilliseconds(20),
            cts.Token);

        Assert.False(continueLoop);
    }

    [Fact]
    public async Task ZeroSlice_FallsBackToDefault()
    {
        // slice 传 0 不能变成忙等：应退回默认 30 秒粒度，这里只看短 delay 能正常到时
        var value = 1;
        var continueLoop = await ConfigWatchDelay.WaitAsync(
            TimeSpan.FromMilliseconds(80),
            value,
            () => value,
            TimeSpan.Zero,
            CancellationToken.None);

        Assert.True(continueLoop);
    }
}
