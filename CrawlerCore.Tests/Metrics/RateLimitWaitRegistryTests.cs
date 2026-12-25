using System;
using CrawlerFramework.CrawlerCore.Metrics;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Metrics;

/// <summary>
/// 限速冷却登记：429 之后"在等哪个域名、还要等几秒"必须能被问到。
/// </summary>
public sealed class RateLimitWaitRegistryTests
{
    [Fact]
    public void RetryAfter_IsTurnedIntoRemainingSeconds()
    {
        var registry = new RateLimitWaitRegistry();
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

        registry.Register("http://slow.test/page", 7, now);
        var wait = Assert.Single(registry.Snapshot(now.AddSeconds(2)));

        Assert.Equal("slow.test", wait.Domain);
        Assert.Equal(7, wait.RetryAfterSeconds);
        Assert.Equal(5, wait.RemainingSeconds, 1);
        Assert.Equal(now.AddSeconds(7), wait.UntilUtc);
    }

    [Fact]
    public void MissingRetryAfter_UsesDefaultWait()
    {
        var registry = new RateLimitWaitRegistry();
        var now = DateTimeOffset.UtcNow;

        registry.Register("http://slow.test/page", null, now);
        var wait = Assert.Single(registry.Snapshot(now));

        Assert.Null(wait.RetryAfterSeconds);
        Assert.Equal(RateLimitWaitRegistry.DefaultWaitSeconds, wait.WaitSeconds);
    }

    [Fact]
    public void ExpiredWait_IsNotReported()
    {
        var registry = new RateLimitWaitRegistry();
        var now = DateTimeOffset.UtcNow;

        registry.Register("http://slow.test/page", 2, now);

        Assert.Empty(registry.Snapshot(now.AddSeconds(3)));
    }

    [Fact]
    public void SameDomain_KeepsLatestWait()
    {
        var registry = new RateLimitWaitRegistry();
        var now = DateTimeOffset.UtcNow;

        registry.Register("http://slow.test/a", 3, now);
        registry.Register("http://slow.test/b", 9, now.AddSeconds(1));

        var wait = Assert.Single(registry.Snapshot(now.AddSeconds(1)));
        Assert.Equal("http://slow.test/b", wait.Url);
    }

    [Fact]
    public void NonDefaultPort_IsPartOfTheKey()
    {
        var registry = new RateLimitWaitRegistry();
        var now = DateTimeOffset.UtcNow;

        registry.Register("http://slow.test:8080/a", 5, now);
        registry.Register("http://slow.test:8081/a", 5, now);

        Assert.Equal(2, registry.Snapshot(now).Count);
        Assert.Contains(registry.Snapshot(now), w => w.Domain == "slow.test:8080");
    }

    [Fact]
    public void InvalidUrl_IsIgnored()
    {
        var registry = new RateLimitWaitRegistry();

        registry.Register("not-a-url", 5);
        registry.Register(string.Empty, 5);

        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void Reset_ClearsEverything()
    {
        var registry = new RateLimitWaitRegistry();
        registry.Register("http://slow.test/a", 30);

        registry.Reset();

        Assert.Empty(registry.Snapshot());
    }
}
