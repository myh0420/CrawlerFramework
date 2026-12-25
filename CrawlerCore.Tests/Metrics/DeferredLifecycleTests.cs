using System;
using CrawlerFramework.CrawlerCore.Metrics;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Metrics;

/// <summary>
/// "重投中"样本的存活时间与溢出计数：临时状态必须有寿命，丢掉多少也必须说。
/// </summary>
public sealed class DeferredLifecycleTests
{
    [Fact]
    public void WithinTtl_SampleIsLive()
    {
        var ledger = new RunFailureLedger(TimeSpan.FromMinutes(1));
        ledger.RecordDeferred("http://a.test/1", 503, "Http", "temporary");

        Assert.Single(ledger.GetDeferredLive());
        Assert.Equal((1, 0), ledger.CountDeferredByAge());
    }

    [Fact]
    public void BeyondTtl_SampleBecomesStale_AndLeavesRecent()
    {
        var ledger = new RunFailureLedger(TimeSpan.FromMinutes(1));
        ledger.RecordDeferred("http://a.test/1", 503, "Http", "temporary");

        var later = DateTimeOffset.UtcNow.AddMinutes(2);

        // 重投是一次有时限的动作：超过 TTL 就不该再显示"还在重投中"
        Assert.Empty(ledger.GetDeferredLive(later));
        Assert.Empty(ledger.GetDeferredRecent(10, later));
        Assert.Equal((0, 1), ledger.CountDeferredByAge(later));

        // 累计口径不变：它确实发生过
        Assert.Equal(1, ledger.DeferredTotal);
    }

    [Fact]
    public void OverflowingSamples_AreCountedSeparately()
    {
        var ledger = new RunFailureLedger();
        var extra = 5;

        for (var i = 0; i < RunFailureLedger.MaxDeferredSamples + extra; i++)
        {
            ledger.RecordDeferred($"http://a.test/{i}", 503, "Http", "temporary");
        }

        // 队列只留最近 N 条，被挤掉多少必须能算出来 —— 否则"最近 20 条"看起来像"总共 20 次"
        Assert.Equal(extra, ledger.DeferredDroppedTotal);
        Assert.Equal(RunFailureLedger.MaxDeferredSamples + extra, ledger.DeferredTotal);
        Assert.Equal(RunFailureLedger.MaxDeferredSamples, ledger.GetDeferredLive().Count);
    }

    [Fact]
    public void Reset_ClearsDroppedCounter()
    {
        var ledger = new RunFailureLedger();
        for (var i = 0; i < RunFailureLedger.MaxDeferredSamples + 1; i++)
        {
            ledger.RecordDeferred($"http://a.test/{i}", 503, "Http", null);
        }

        ledger.Reset();

        Assert.Equal(0, ledger.DeferredDroppedTotal);
        Assert.Equal(0, ledger.DeferredTotal);
    }
}
