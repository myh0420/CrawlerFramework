// CrawlerCore/Metrics/RateLimitWaitRegistry.cs
namespace CrawlerFramework.CrawlerCore.Metrics;

using System.Collections.Concurrent;

/// <summary>
/// 一条"某域名正在限速冷却中"的记录.
/// </summary>
public sealed class RateLimitWait
{
    /// <summary>Gets 域名（或主机:端口）.</summary>
    public string Domain { get; init; } = string.Empty;

    /// <summary>Gets 触发限速的那个 URL.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Gets 服务端给的 Retry-After 秒数（没给则为 null）.</summary>
    public double? RetryAfterSeconds { get; init; }

    /// <summary>Gets 实际采用的等待秒数（服务端没给时用默认值）.</summary>
    public double WaitSeconds { get; init; }

    /// <summary>Gets 记录时间（UTC）.</summary>
    public DateTimeOffset AtUtc { get; init; }

    /// <summary>Gets 冷却结束时间（UTC）.</summary>
    public DateTimeOffset UntilUtc { get; init; }

    /// <summary>Gets 剩余秒数（快照时刻计算，最小 0）.</summary>
    public double RemainingSeconds { get; init; }
}

/// <summary>
/// 记录"哪个域名正在等限速冷却、还要等多久".
/// </summary>
/// <remarks>
/// <para>
/// 429 的语义是"这个域名在限速我们"，处理方式是整域退避：把这一页放回队列、冷却结束后再来。
/// 原来这件事只发生在调度器内部 —— 面板上能看到的只有一条 <c>RateLimited</c> 的 deferred 记录，
/// 却答不出"在等谁、还要等多久、是不是已经等完了"。运维看到请求数不动时，最想知道的就是这个。
/// </para>
/// <para>
/// 同一域名只保留最近一次（后到的 429 会刷新结束时间）。已经到期的记录留在字典里也不影响判断，
/// <see cref="Snapshot"/> 会按当前时间过滤并顺便清掉明显过期的条目，避免字典无限增长。
/// </para>
/// </remarks>
public sealed class RateLimitWaitRegistry
{
    /// <summary>服务端没给 <c>Retry-After</c> 时假定的等待秒数.</summary>
    public const double DefaultWaitSeconds = 30;

    private static readonly TimeSpan RetentionAfterExpiry = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, RateLimitWait> waits = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 记一条限速冷却.
    /// </summary>
    /// <param name="url">触发 429 的 URL.</param>
    /// <param name="retryAfterSeconds">服务端给的 Retry-After（可空/可小于等于 0）.</param>
    /// <param name="now">当前时间（测试用；为空取 UTC 现在）.</param>
    public void Register(string url, double? retryAfterSeconds, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return;
        }

        var at = now ?? DateTimeOffset.UtcNow;
        var wait = retryAfterSeconds is > 0 ? retryAfterSeconds.Value : DefaultWaitSeconds;
        var domain = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

        this.waits[domain] = new RateLimitWait
        {
            Domain = domain,
            Url = url,
            RetryAfterSeconds = retryAfterSeconds is > 0 ? retryAfterSeconds : null,
            WaitSeconds = wait,
            AtUtc = at,
            UntilUtc = at.AddSeconds(wait),
        };
    }

    /// <summary>
    /// 取当前仍在冷却中的记录（按剩余时间升序），并清掉过期很久的条目.
    /// </summary>
    /// <param name="now">当前时间（测试用；为空取 UTC 现在）.</param>
    /// <returns>仍在冷却中的记录列表.</returns>
    public IReadOnlyList<RateLimitWait> Snapshot(DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var result = new List<RateLimitWait>();

        foreach (var pair in this.waits)
        {
            var entry = pair.Value;
            if (entry.UntilUtc + RetentionAfterExpiry < at)
            {
                this.waits.TryRemove(pair.Key, out _);
                continue;
            }

            var remaining = (entry.UntilUtc - at).TotalSeconds;
            if (remaining <= 0)
            {
                continue;
            }

            result.Add(new RateLimitWait
            {
                Domain = entry.Domain,
                Url = entry.Url,
                RetryAfterSeconds = entry.RetryAfterSeconds,
                WaitSeconds = entry.WaitSeconds,
                AtUtc = entry.AtUtc,
                UntilUtc = entry.UntilUtc,
                RemainingSeconds = Math.Round(remaining, 1),
            });
        }

        return result.OrderByDescending(w => w.RemainingSeconds).ToList();
    }

    /// <summary>清空（新的抓取轮次开始时调用）.</summary>
    public void Reset() => this.waits.Clear();
}
