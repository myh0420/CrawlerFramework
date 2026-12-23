// CrawlerEntity/Diagnostics/ShellPageDiagnostics.cs
using System.Collections.Concurrent;

namespace CrawlerFramework.CrawlerEntity.Diagnostics;

/// <summary>
/// 按域名汇总"判定需要渲染、但没拿到渲染结果"的壳页（进程内、不落盘）。
/// </summary>
/// <remarks>
/// <para>
/// 存在的唯一目的是**调阈值**：<c>minVisibleTextLength</c> 调大更全更慢、调小更快但可能留半壳，
/// 而"某个站到底该不该调"这个问题，光看一个全局 <c>shellOnlyPages</c> 数字答不了——
/// 得知道是哪几个域名、各多少页、这些页的可见文字有多少。
/// </para>
/// <para>
/// 因此这里只保留"最近一次观察到的事实"，不做历史、不做导出：进程重启归零，
/// 与 <c>lastRunAt</c> 之类的运行期状态同一口径。
/// </para>
/// </remarks>
public sealed class ShellPageDiagnostics
{
    /// <summary>
    /// 最多记录多少个域名；超出后不再收录新域名（已收录的继续累加），避免被扫描型站点撑爆内存。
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
    /// 记录一次壳页。
    /// </summary>
    /// <param name="url">页面地址。</param>
    /// <param name="visibleTextChars">可见文字长度。</param>
    /// <param name="htmlChars">HTML 原始长度。</param>
    /// <returns>true 表示已记录；false 表示域名数超上限被丢弃。</returns>
    public bool Record(string? url, int visibleTextChars, int htmlChars)
    {
        var host = ExtractHost(url);
        if (host.Length == 0)
        {
            return false;
        }

        if (this.byHost.TryGetValue(host, out var existing))
        {
            existing.Add(url ?? string.Empty, visibleTextChars, htmlChars);
            return true;
        }

        if (this.byHost.Count >= MaxHosts)
        {
            Interlocked.Increment(ref this.dropped);
            return false;
        }

        var entry = new HostEntry(host);
        entry.Add(url ?? string.Empty, visibleTextChars, htmlChars);
        if (this.byHost.TryAdd(host, entry))
        {
            return true;
        }

        // 竞态下别人先加了，退回累加到已有条目
        this.byHost[host].Add(url ?? string.Empty, visibleTextChars, htmlChars);
        return true;
    }

    /// <summary>
    /// 取当前快照（按壳页数降序）。
    /// </summary>
    /// <param name="top">最多返回多少个域名。</param>
    /// <returns>快照。</returns>
    public ShellPageDiagnosticsSnapshot Snapshot(int top = 20)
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

        return new ShellPageDiagnosticsSnapshot
        {
            Total = stats.Sum(stat => stat.Count),
            HostCount = stats.Count,
            DroppedHosts = (int)Interlocked.Read(ref this.dropped),
            Hosts = stats.Take(top).ToList(),
        };
    }

    /// <summary>
    /// 清空统计（改完阈值重新观测时用）。
    /// </summary>
    public void Reset()
    {
        this.byHost.Clear();
        Interlocked.Exchange(ref this.dropped, 0);
    }

    /// <summary>
    /// 从 URL 取主机名；非法 URL 返回空串。
    /// </summary>
    /// <param name="url">页面地址。</param>
    /// <returns>主机名。</returns>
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

        public int LastVisibleTextChars { get; private set; }

        public int LastHtmlChars { get; private set; }

        public DateTime LastSeenAtUtc { get; private set; } = DateTime.UtcNow;

        public void Add(string url, int visibleTextChars, int htmlChars)
        {
            Interlocked.Increment(ref this.count);

            // "最近一次"不做锁：并发下偶尔交错只会让样本差一页，不影响调阈值的结论
            this.LastUrl = url;
            this.LastVisibleTextChars = visibleTextChars;
            this.LastHtmlChars = htmlChars;
            this.LastSeenAtUtc = DateTime.UtcNow;
        }

        public ShellPageHostStat ToStat() => new()
        {
            Host = this.Host,
            Count = (int)Interlocked.Read(ref this.count),
            LastUrl = this.LastUrl,
            LastVisibleTextChars = this.LastVisibleTextChars,
            LastHtmlChars = this.LastHtmlChars,
            LastSeenAtUtc = this.LastSeenAtUtc,
        };
    }
}

/// <summary>
/// 壳页诊断快照。
/// </summary>
public sealed class ShellPageDiagnosticsSnapshot
{
    /// <summary>
    /// Gets or sets 记录的壳页总数。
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
    /// Gets or sets 按壳页数降序的域名统计。
    /// </summary>
    public IReadOnlyList<ShellPageHostStat> Hosts { get; set; } = [];
}

/// <summary>
/// 单个域名的壳页统计。
/// </summary>
public sealed class ShellPageHostStat
{
    /// <summary>
    /// Gets or sets 主机名。
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 该域名的壳页数。
    /// </summary>
    public int Count { get; set; }

    /// <summary>
    /// Gets or sets 最近一次壳页地址。
    /// </summary>
    public string LastUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 最近一次壳页的可见文字长度（调 minVisibleTextLength 的直接依据）。
    /// </summary>
    public int LastVisibleTextChars { get; set; }

    /// <summary>
    /// Gets or sets 最近一次壳页的 HTML 长度。
    /// </summary>
    public int LastHtmlChars { get; set; }

    /// <summary>
    /// Gets or sets 最近一次观测时间（UTC）。
    /// </summary>
    public DateTime LastSeenAtUtc { get; set; }
}
