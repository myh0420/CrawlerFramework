// CrawlerEntity/Diagnostics/ThinContentDiagnostics.cs
using System.Collections.Concurrent;

namespace CrawlerFramework.CrawlerEntity.Diagnostics;

/// <summary>
/// 按域名汇总"正文比 <c>minContentLength</c> 还短"的页面（进程内、不落盘）。
/// </summary>
/// <remarks>
/// <para>
/// 与 <see cref="ShellPageDiagnostics"/> 同一套思路，但管的是另一条阈值：壳页判据看的是
/// **下载侧可见文字**（够不够判断"该去渲染"），这里看的是**解析侧正文**（够不够像一篇文章）。
/// 两者会重合，但不能互相替代：列表页、登录墙、错误页都是"正文很短"却不像壳页的页面。
/// </para>
/// <para>
/// 之所以要按域名分开：<c>minContentLength</c> 是全局一个值，而"这个值对某站是否合理"只能按站看。
/// 一个导航型站点全站正文都短，把全局阈值调低会放过真正的内容站薄页面；
/// 反过来给内容站调高，又会让列表页全被判薄。有了按域名的分布，才有调阈值的依据。
/// </para>
/// <para>
/// 只记最近一次观测的事实，不落盘、重启归零：这是运维观测面，不是业务数据。
/// </para>
/// </remarks>
public sealed class ThinContentDiagnostics
{
    /// <summary>
    /// 最多记录多少个域名；超出后不再收录新域名（已收录的继续累加）。
    /// </summary>
    public const int MaxHosts = 200;

    /// <summary>
    /// 按域名（大小写不敏感）聚合的统计。
    /// </summary>
    private readonly ConcurrentDictionary<string, HostEntry> byHost = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 因为域名数超上限而被丢弃的次数。
    /// </summary>
    private long dropped;

    /// <summary>
    /// 记录一次"正文过薄"的观测。
    /// </summary>
    /// <param name="url">页面地址.</param>
    /// <param name="contentChars">正文有效字符数（已剔除空白）.</param>
    /// <param name="threshold">当时的判定阈值（<c>minContentLength</c>）.</param>
    /// <returns>true 表示已记录；false 表示域名数超上限或 URL 非法被丢弃.</returns>
    public bool Record(string? url, int contentChars, int threshold)
    {
        var host = ExtractHost(url);
        if (host.Length == 0)
        {
            return false;
        }

        if (this.byHost.TryGetValue(host, out var existing))
        {
            existing.Add(url ?? string.Empty, contentChars, threshold);
            return true;
        }

        if (this.byHost.Count >= MaxHosts)
        {
            Interlocked.Increment(ref this.dropped);
            return false;
        }

        var entry = new HostEntry(host);
        entry.Add(url ?? string.Empty, contentChars, threshold);
        if (this.byHost.TryAdd(host, entry))
        {
            return true;
        }

        // 竞态下别人先加了，退回累加到已有条目
        this.byHost[host].Add(url ?? string.Empty, contentChars, threshold);
        return true;
    }

    /// <summary>
    /// 取当前快照（按薄页面数降序）.
    /// </summary>
    /// <param name="top">最多返回多少个域名.</param>
    /// <returns>快照.</returns>
    public ThinContentDiagnosticsSnapshot Snapshot(int top = 20)
    {
        if (top <= 0)
        {
            top = 1;
        }

        var stats = this.byHost.Values
            .Select(entry => entry.ToStat())
            .OrderByDescending(stat => stat.Count)
            .ThenBy(stat => stat.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ThinContentDiagnosticsSnapshot
        {
            Total = stats.Sum(stat => stat.Count),
            HostCount = stats.Count,
            DroppedHosts = (int)Interlocked.Read(ref this.dropped),

            // 最短的那一页是"这个站的正文到底有多薄"的最直接证据
            MinContentChars = stats.Count == 0 ? 0 : stats.Min(stat => stat.LastContentChars),
            Hosts = stats.Take(top).ToList(),
        };
    }

    /// <summary>
    /// 清空统计（改完阈值重新观测时用）.
    /// </summary>
    public void Reset()
    {
        this.byHost.Clear();
        Interlocked.Exchange(ref this.dropped, 0);
    }

    private static string ExtractHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
    }

    /// <summary>
    /// 单个域名的可变计数。
    /// </summary>
    private sealed class HostEntry
    {
        private long count;

        public HostEntry(string host)
        {
            this.Host = host;
        }

        public string Host { get; }

        public string LastUrl { get; private set; } = string.Empty;

        public int LastContentChars { get; private set; }

        public int LastThreshold { get; private set; }

        public DateTime LastSeenAtUtc { get; private set; } = DateTime.UtcNow;

        public void Add(string url, int contentChars, int threshold)
        {
            Interlocked.Increment(ref this.count);

            // "最近一次"不做锁：并发下偶尔交错只会让样本差一页，不影响调阈值的结论
            this.LastUrl = url;
            this.LastContentChars = contentChars;
            this.LastThreshold = threshold;
            this.LastSeenAtUtc = DateTime.UtcNow;
        }

        public ThinContentHostStat ToStat() => new()
        {
            Host = this.Host,
            Count = (int)Interlocked.Read(ref this.count),
            LastUrl = this.LastUrl,
            LastContentChars = this.LastContentChars,
            LastThreshold = this.LastThreshold,
            LastSeenAtUtc = this.LastSeenAtUtc,
        };
    }
}

/// <summary>
/// 薄正文诊断快照。
/// </summary>
public sealed class ThinContentDiagnosticsSnapshot
{
    /// <summary>
    /// Gets or sets 记录到的薄页面总数。
    /// </summary>
    public int Total { get; set; }

    /// <summary>
    /// Gets or sets 已收录的域名数。
    /// </summary>
    public int HostCount { get; set; }

    /// <summary>
    /// Gets or sets 因域名数超上限被丢弃的次数。
    /// </summary>
    public int DroppedHosts { get; set; }

    /// <summary>
    /// Gets or sets 各域名里最短的那次正文长度（判断"这个站本来就这么薄"用）。
    /// </summary>
    public int MinContentChars { get; set; }

    /// <summary>
    /// Gets or sets 按薄页面数降序的域名统计。
    /// </summary>
    public IReadOnlyList<ThinContentHostStat> Hosts { get; set; } = [];
}

/// <summary>
/// 单个域名的薄正文统计。
/// </summary>
public sealed class ThinContentHostStat
{
    /// <summary>
    /// Gets or sets 主机名。
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 该域名的薄页面数。
    /// </summary>
    public int Count { get; set; }

    /// <summary>
    /// Gets or sets 最近一次薄页面地址。
    /// </summary>
    public string LastUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 最近一次薄页面的正文有效字符数。
    /// </summary>
    public int LastContentChars { get; set; }

    /// <summary>
    /// Gets or sets 最近一次判定用的阈值（运行期改过 minContentLength 时能看出来）。
    /// </summary>
    public int LastThreshold { get; set; }

    /// <summary>
    /// Gets or sets 最近一次观测时间（UTC）。
    /// </summary>
    public DateTime LastSeenAtUtc { get; set; }
}
