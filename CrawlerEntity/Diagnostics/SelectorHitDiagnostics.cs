// CrawlerEntity/Diagnostics/SelectorHitDiagnostics.cs
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace CrawlerFramework.CrawlerEntity.Diagnostics;

/// <summary>
/// 按（域名 + 字段规则）统计选择器命中方式（进程内、不落盘）。
/// </summary>
/// <remarks>
/// <para>
/// 自适应选择器的价值只能用"命中率"证明：<c>exact</c> 高说明 XPath 还准；
/// <c>lastGood</c> / <c>adaptive</c> 高说明站点已经改版、靠指纹在续命（该去改 XPath 了）；
/// <c>miss</c> 高说明这条规则基本废了，抓下来的数据是空的。
/// </para>
/// <para>
/// 之前这些信息只散落在 Information/Warning 日志里，而日志里回答不了
/// "这站点这一周到底命中多少"——没有分母。这里把分母补上：每条规则被尝试了几次、其中各方式各几次。
/// 与 <see cref="ShellPageDiagnostics"/> 同口径：只记最近一次观测的事实，重启归零。
/// </para>
/// </remarks>
public sealed class SelectorHitDiagnostics
{
    /// <summary>
    /// 最多记录多少条（域名 + 规则）；超出后新条目被丢弃并计数，避免被扫描型爬虫撑爆内存。
    /// </summary>
    public const int MaxEntries = 500;

    /// <summary>
    /// 连续多少次未命中才算"站点改版"告警.
    /// </summary>
    /// <remarks>
    /// 取 5 是因为正常站点偶尔有列表页、登录墙这类结构不同的页面；
    /// 连续 5 页同一字段彻底取不到，基本只剩"改版/被换了模板"一种解释。
    /// </remarks>
    public const int StructureAlertMinConsecutiveMisses = 5;

    /// <summary>
    /// 单次快照最多返回多少条告警（首页横幅只展示前几条，其余靠 /diagnostics 接口看）.
    /// </summary>
    public const int MaxAlerts = 20;

    /// <summary>
    /// 按 (host, rule) 聚合；key 用分隔符拼接，比较时大小写不敏感。
    /// </summary>
    private readonly ConcurrentDictionary<string, Entry> byKey = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 因为条目数超上限而被丢弃的次数。
    /// </summary>
    private long dropped;

    /// <summary>
    /// 记一次抽取尝试的结果。
    /// </summary>
    /// <param name="host">域名（可空，空串归到 "(unknown)"）。</param>
    /// <param name="rule">字段规则名。</param>
    /// <param name="kind">命中方式。</param>
    /// <param name="url">页面地址，仅留最近一次。</param>
    /// <returns>true 表示已记录；false 表示条目数超上限被丢弃。</returns>
    public bool Record(string? host, string rule, SelectorHitKind kind, string? url = null)
    {
        var normalizedHost = string.IsNullOrWhiteSpace(host) ? "(unknown)" : host.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(rule))
        {
            return false;
        }

        var key = normalizedHost + "\u001f" + rule;
        if (this.byKey.TryGetValue(key, out var existing))
        {
            existing.Record(kind, url);
            return true;
        }

        if (this.byKey.Count >= MaxEntries)
        {
            Interlocked.Increment(ref this.dropped);
            return false;
        }

        var entry = new Entry(normalizedHost, rule);
        entry.Record(kind, url);
        if (this.byKey.TryAdd(key, entry))
        {
            return true;
        }

        // 竞态下别人先加了，退回累加到已有条目
        this.byKey[key].Record(kind, url);
        return true;
    }

    /// <summary>
    /// 取当前快照（按尝试次数降序）。
    /// </summary>
    /// <param name="top">最多返回多少条规则。</param>
    /// <returns>快照。</returns>
    public SelectorHitSnapshot Snapshot(int top = 20)
    {
        if (top <= 0)
        {
            top = 1;
        }

        var all = this.byKey.Values.Select(entry => entry.ToStat()).ToList();
        var ordered = all
            .OrderByDescending(stat => stat.Attempts)
            .ThenByDescending(stat => stat.Misses)
            .ThenBy(stat => stat.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(stat => stat.Rule, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var attempts = ordered.Sum(stat => stat.Attempts);
        var exact = ordered.Sum(stat => stat.Exact);
        var lastGood = ordered.Sum(stat => stat.LastGood);
        var adaptive = ordered.Sum(stat => stat.Adaptive);
        var misses = ordered.Sum(stat => stat.Misses);
        var errors = ordered.Sum(stat => stat.Errors);
        var suspects = ordered.Sum(stat => stat.Suspects);

        var alerts = BuildAlerts(ordered);

        return new SelectorHitSnapshot
        {
            Attempts = attempts,
            Exact = exact,
            LastGood = lastGood,
            Adaptive = adaptive,
            Misses = misses,
            Errors = errors,
            Suspects = suspects,
            // 分母为 0 时给 0 而不是 NaN：接口上出现 NaN 会让前端图表整块空白
            HitRate = Ratio(exact + lastGood + adaptive, attempts),
            ExactRate = Ratio(exact, attempts),
            AdaptiveRescueRate = Ratio(lastGood + adaptive, attempts),
            RuleCount = ordered.Count,
            RuleHostCount = ordered.Select(stat => stat.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            DroppedEntries = (int)Interlocked.Read(ref this.dropped),
            Rules = ordered.Take(top).ToList(),
            StructureAlertCount = alerts.Count,
            StructureAlertHostCount = alerts.Select(alert => alert.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            StructureAlerts = alerts.Take(MaxAlerts).ToList(),
        };
    }

    /// <summary>
    /// 按"连续未命中"生成改版告警：整站多条规则一起哑火要排在最前面.
    /// </summary>
    /// <param name="ordered">按尝试次数降序的规则统计.</param>
    /// <returns>告警列表（未截断）.</returns>
    private static List<StructureAlert> BuildAlerts(IReadOnlyList<SelectorRuleHitStat> ordered)
    {
        var alerting = ordered
            .Where(stat => stat.ConsecutiveMisses >= StructureAlertMinConsecutiveMisses)
            .ToList();

        var alerts = new List<StructureAlert>();
        foreach (var stat in alerting.OrderByDescending(stat => stat.ConsecutiveMisses))
        {
            alerts.Add(StructureAlert.ForRule(stat));
        }

        // 同一域名两条以上规则同时连续哑火，比单条规则失效更像整站改版
        foreach (var group in alerting
                     .GroupBy(stat => stat.Host, StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() >= 2))
        {
            alerts.Insert(0, StructureAlert.ForHost(group.Key, group.ToList()));
        }

        return alerts;
    }

    /// <summary>
    /// 清空统计（改完 XPath 重新观测时用）。
    /// </summary>
    public void Reset()
    {
        this.byKey.Clear();
        Interlocked.Exchange(ref this.dropped, 0);
    }

    private static double Ratio(int numerator, int denominator)
    {
        return denominator <= 0 ? 0d : Math.Round((double)numerator / denominator, 4);
    }

    /// <summary>
    /// 单条（域名 + 规则）的可变计数。
    /// </summary>
    private sealed class Entry
    {
        private int attempts;
        private int exact;
        private int lastGood;
        private int adaptive;
        private int misses;
        private int errors;
        private int suspects;
        private int consecutiveMisses;

        public Entry(string host, string rule)
        {
            this.Host = host;
            this.Rule = rule;
        }

        public string Host { get; }

        public string Rule { get; }

        public string LastUrl { get; private set; } = string.Empty;

        public DateTime LastSeenAtUtc { get; private set; } = DateTime.UtcNow;

        public void Record(SelectorHitKind kind, string? url)
        {
            Interlocked.Increment(ref this.attempts);
            switch (kind)
            {
                case SelectorHitKind.Exact:
                    Interlocked.Increment(ref this.exact);
                    Interlocked.Exchange(ref this.consecutiveMisses, 0);
                    break;
                case SelectorHitKind.LastGood:
                    Interlocked.Increment(ref this.lastGood);
                    Interlocked.Exchange(ref this.consecutiveMisses, 0);
                    break;
                case SelectorHitKind.Adaptive:
                    Interlocked.Increment(ref this.adaptive);
                    Interlocked.Exchange(ref this.consecutiveMisses, 0);
                    break;
                case SelectorHitKind.Error:
                    // 异常是"配置/代码错"，不是"页面结构变了"：只计错误数，不累加也不清零连续未命中，
                    // 否则一条写错的 CSS 会被算成站点改版，真改版时又会被异常打断计数
                    Interlocked.Increment(ref this.errors);
                    break;
                case SelectorHitKind.Suspect:
                    // 结构相似但文本形态不符：既不算命中（不进命中率），也照"没取到"处理
                    Interlocked.Increment(ref this.suspects);
                    Interlocked.Increment(ref this.consecutiveMisses);
                    break;
                case SelectorHitKind.Miss:
                    Interlocked.Increment(ref this.misses);
                    Interlocked.Increment(ref this.consecutiveMisses);
                    break;
                default:
                    Interlocked.Increment(ref this.misses);
                    Interlocked.Increment(ref this.consecutiveMisses);
                    break;
            }

            // "最近一次"不做锁：并发下偶尔交错只会让样本差一页，不影响判断该不该改 XPath
            if (!string.IsNullOrEmpty(url))
            {
                this.LastUrl = url;
            }

            this.LastSeenAtUtc = DateTime.UtcNow;
        }

        public SelectorRuleHitStat ToStat()
        {
            var total = Volatile.Read(ref this.attempts);
            var exact = Volatile.Read(ref this.exact);
            var lastGood = Volatile.Read(ref this.lastGood);
            var adaptive = Volatile.Read(ref this.adaptive);
            var misses = Volatile.Read(ref this.misses);
            var errors = Volatile.Read(ref this.errors);
            var suspects = Volatile.Read(ref this.suspects);
            var consecutive = Volatile.Read(ref this.consecutiveMisses);

            return new SelectorRuleHitStat
            {
                Host = this.Host,
                Rule = this.Rule,
                Attempts = total,
                Exact = exact,
                LastGood = lastGood,
                Adaptive = adaptive,
                Misses = misses,
                Errors = errors,
                Suspects = suspects,
                ConsecutiveMisses = consecutive,
                HitRate = Ratio(exact + lastGood + adaptive, total),
                AdaptiveRescueRate = Ratio(lastGood + adaptive, total),
                LastUrl = this.LastUrl,
                LastSeenAtUtc = this.LastSeenAtUtc,
            };
        }
    }
}

/// <summary>
/// 一次抽取尝试的命中方式。
/// </summary>
public enum SelectorHitKind
{
    /// <summary>
    /// 配置的 XPath 直接命中。
    /// </summary>
    Exact = 0,

    /// <summary>
    /// XPath 失效，但沿用了上次成功的绝对路径（站点只是换了 class）。
    /// </summary>
    LastGood = 1,

    /// <summary>
    /// XPath 失效，靠元素结构相似度重找命中（站点改了层级）。
    /// </summary>
    Adaptive = 2,

    /// <summary>
    /// 直接命中和自适应都没找到。
    /// </summary>
    Miss = 3,

    /// <summary>
    /// 抽取过程抛异常（单条规则失败，不影响其他字段）。
    /// </summary>
    Error = 4,

    /// <summary>
    /// 自愈命中但文本形态不符：结构像、内容不像，按未命中处理。
    /// </summary>
    Suspect = 5,
}

/// <summary>
/// 选择器命中统计快照。
/// </summary>
public sealed class SelectorHitSnapshot
{
    /// <summary>
    /// Gets or sets 规则被尝试的总次数（所有域名合计）.
    /// </summary>
    public int Attempts { get; set; }

    /// <summary>
    /// Gets or sets XPath 直接命中次数.
    /// </summary>
    public int Exact { get; set; }

    /// <summary>
    /// Gets or sets 沿用历史路径命中次数.
    /// </summary>
    public int LastGood { get; set; }

    /// <summary>
    /// Gets or sets 结构相似度重定位命中次数.
    /// </summary>
    public int Adaptive { get; set; }

    /// <summary>
    /// Gets or sets 完全未命中的次数.
    /// </summary>
    public int Misses { get; set; }

    /// <summary>
    /// Gets or sets 抽取抛异常的次数.
    /// </summary>
    public int Errors { get; set; }

    /// <summary>
    /// Gets or sets 自愈命中但文本形态不符、按未命中处理的次数.
    /// </summary>
    public int Suspects { get; set; }

    /// <summary>
    /// Gets or sets 总命中率（直接 + 历史路径 + 自适应）/ 尝试次数.
    /// </summary>
    public double HitRate { get; set; }

    /// <summary>
    /// Gets or sets 直接命中率（判断 XPath 是否还准）.
    /// </summary>
    public double ExactRate { get; set; }

    /// <summary>
    /// Gets or sets 自适应救回率（判断指纹机制是否在替 XPath 续命）.
    /// </summary>
    public double AdaptiveRescueRate { get; set; }

    /// <summary>
    /// Gets or sets 已收录的（域名 + 规则）条数.
    /// </summary>
    public int RuleCount { get; set; }

    /// <summary>
    /// Gets or sets 已收录的域名数.
    /// </summary>
    public int RuleHostCount { get; set; }

    /// <summary>
    /// Gets or sets 因条目数超上限被丢弃的次数.
    /// </summary>
    public int DroppedEntries { get; set; }

    /// <summary>
    /// Gets or sets 改版告警条数（连续未命中达阈值的规则 + 整站告警）.
    /// </summary>
    public int StructureAlertCount { get; set; }

    /// <summary>
    /// Gets or sets 涉及告警的域名数.
    /// </summary>
    public int StructureAlertHostCount { get; set; }

    /// <summary>
    /// Gets or sets 告警明细（整站告警在前，最多 <see cref="SelectorHitDiagnostics.MaxAlerts"/> 条）.
    /// </summary>
    public IReadOnlyList<StructureAlert> StructureAlerts { get; set; } = [];

    /// <summary>
    /// Gets or sets 按尝试次数降序的规则明细.
    /// </summary>
    public IReadOnlyList<SelectorRuleHitStat> Rules { get; set; } = [];
}

/// <summary>
/// 单条（域名 + 规则）的命中统计。
/// </summary>
public sealed class SelectorRuleHitStat
{
    /// <summary>
    /// Gets or sets 域名.
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 字段规则名.
    /// </summary>
    public string Rule { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 尝试次数.
    /// </summary>
    public int Attempts { get; set; }

    /// <summary>
    /// Gets or sets 直接命中次数.
    /// </summary>
    public int Exact { get; set; }

    /// <summary>
    /// Gets or sets 沿用历史路径命中次数.
    /// </summary>
    public int LastGood { get; set; }

    /// <summary>
    /// Gets or sets 结构重定位命中次数.
    /// </summary>
    public int Adaptive { get; set; }

    /// <summary>
    /// Gets or sets 未命中次数.
    /// </summary>
    public int Misses { get; set; }

    /// <summary>
    /// Gets or sets 自愈命中但文本形态不符、已按未命中处理的次数.
    /// </summary>
    public int Suspects { get; set; }

    /// <summary>
    /// Gets or sets 截止目前的连续未命中次数（命中一次即清零）.
    /// </summary>
    public int ConsecutiveMisses { get; set; }

    /// <summary>
    /// Gets or sets 异常次数.
    /// </summary>
    public int Errors { get; set; }

    /// <summary>
    /// Gets or sets 命中率.
    /// </summary>
    public double HitRate { get; set; }

    /// <summary>
    /// Gets or sets 自适应救回率.
    /// </summary>
    public double AdaptiveRescueRate { get; set; }

    /// <summary>
    /// Gets or sets 最近一次尝试的页面地址.
    /// </summary>
    public string LastUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 最近一次尝试时间（UTC）.
    /// </summary>
    public DateTime LastSeenAtUtc { get; set; }
}

/// <summary>
/// 一条"可能改版"的告警：单条规则连续取不到，或整站多条规则一起取不到.
/// </summary>
public sealed class StructureAlert
{
    /// <summary>
    /// Gets or sets 告警级别：<c>rule</c>（单条字段规则）或 <c>host</c>（整站）.
    /// </summary>
    public string Level { get; set; } = "rule";

    /// <summary>
    /// Gets or sets 域名.
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 涉及规则数（<c>rule</c> 级别固定为 1）.
    /// </summary>
    public int RuleCount { get; set; }

    /// <summary>
    /// Gets or sets 最长连续未命中次数.
    /// </summary>
    public int ConsecutiveMisses { get; set; }

    /// <summary>
    /// Gets or sets 累计尝试次数.
    /// </summary>
    public int Attempts { get; set; }

    /// <summary>
    /// Gets or sets 总命中率.
    /// </summary>
    public double HitRate { get; set; }

    /// <summary>
    /// Gets or sets 最近一次尝试的页面地址.
    /// </summary>
    public string LastUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 最近一次尝试时间（UTC）.
    /// </summary>
    public DateTime LastSeenAtUtc { get; set; }

    /// <summary>
    /// Gets or sets 给人看的一句话说明.
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// 由单条规则统计生成告警.
    /// </summary>
    /// <param name="stat">规则统计.</param>
    /// <returns>告警.</returns>
    internal static StructureAlert ForRule(SelectorRuleHitStat stat) => new()
    {
        Level = "rule",
        Host = stat.Host,
        RuleCount = 1,
        ConsecutiveMisses = stat.ConsecutiveMisses,
        Attempts = stat.Attempts,
        HitRate = stat.HitRate,
        LastUrl = stat.LastUrl,
        LastSeenAtUtc = stat.LastSeenAtUtc,
        Message = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "{0} 的字段「{1}」连续 {2} 页没取到（累计 {3} 次、命中率 {4:F0}%），站点可能改版了",
            stat.Host,
            stat.Rule,
            stat.ConsecutiveMisses,
            stat.Attempts,
            stat.HitRate * 100),
    };

    /// <summary>
    /// 由同一域名的多条告警规则生成整站告警.
    /// </summary>
    /// <param name="host">域名.</param>
    /// <param name="stats">该域名下已连续未命中达阈值的规则.</param>
    /// <returns>告警.</returns>
    internal static StructureAlert ForHost(string host, IReadOnlyList<SelectorRuleHitStat> stats) => new()
    {
        Level = "host",
        Host = host,
        RuleCount = stats.Count,
        ConsecutiveMisses = stats.Max(stat => stat.ConsecutiveMisses),
        Attempts = stats.Sum(stat => stat.Attempts),
        HitRate = stats.Average(stat => stat.HitRate),
        LastUrl = stats.Select(stat => stat.LastUrl).LastOrDefault(url => !string.IsNullOrEmpty(url)) ?? string.Empty,
        LastSeenAtUtc = stats.Max(stat => stat.LastSeenAtUtc),
        Message = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "{0} 有 {1} 条字段规则同时连续未命中，整站结构可能改了（建议先去改选择器）",
            host,
            stats.Count),
    };
}
