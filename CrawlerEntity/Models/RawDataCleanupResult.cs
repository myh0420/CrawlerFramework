// <copyright file="RawDataCleanupResult.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 历史 RawData 清理的统计结果.
/// </summary>
/// <remarks>
/// 字段分开报，是因为"符合条件"和"本次动了"不是一回事：
/// 设了 <see cref="RawDataCleanupOptions.MaxRecords"/> 之后，一轮只处理一部分，
/// 运维需要知道还剩多少，而不是只看一个清掉的数字.
/// </remarks>
public sealed class RawDataCleanupResult
{
    /// <summary>
    /// 明细最多回报多少条记录地址：够定位"动了哪些"，又不会把几十万条塞进一个 HTTP 响应.
    /// </summary>
    public const int MaxAffectedUrls = 20;

    /// <summary>
    /// Gets or sets 本次动到的记录地址明细（最多 <see cref="MaxAffectedUrls"/> 条，按处理时间从旧到新）.
    /// </summary>
    /// <remarks>
    /// <para>dry-run 时这里给的是"预计会动到哪些"，用于先看范围再决定执行；真正执行时是"实际动到的"。</para>
    /// <para>只放明细，不放全量：总条数以 <see cref="Cleared"/>（dry-run 时用 <see cref="Selected"/>）为准，
    /// 两者对不上就说明被截断了。没有明细的清理动作无法审计——出了坏记录只能靠人猜是哪几条被改过。</para>
    /// </remarks>
    public IReadOnlyList<string> AffectedUrls { get; set; } = Array.Empty<string>();
    /// <summary>
    /// Gets or sets 扫过的记录总数（文件后端的 JSON 文件数 / SQL 后端的 CrawlResults 行数），
    /// 与时间条件和条数上限都无关.
    /// </summary>
    /// <remarks>
    /// 三个后端必须是同一个口径：<c>Scanned - Eligible</c> 的差值代表"本来就没有 RawData 的记录"
    /// （二进制页、`includeRawData=false` 期间写入的文本页）。如果这里改成只数带 RawData 的，
    /// 与 <see cref="Eligible"/> 的差值就恒为 0，运维看不出"数据没开原始字节"和"已经清完了"的区别.
    /// </remarks>
    public long Scanned { get; set; }

    /// <summary>
    /// Gets or sets 满足时间条件且仍带 RawData 的记录数（未受条数上限约束）.
    /// </summary>
    public long Eligible { get; set; }

    /// <summary>
    /// Gets or sets 本次实际处理的记录数（受条数上限约束后）.
    /// </summary>
    public long Selected { get; set; }

    /// <summary>
    /// Gets or sets 实际清掉的记录数；dry-run 时恒为 0.
    /// </summary>
    public long Cleared { get; set; }

    /// <summary>
    /// Gets or sets 本次处理涉及的 RawData 字节数，即预计释放（dry-run）或已释放的空间.
    /// </summary>
    public long EstimatedBytesFreed { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 本轮是试运行.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Gets or sets 本次清完后仍待清理的记录数（<c>Eligible - Cleared</c>，非负）.
    /// </summary>
    /// <remarks>
    /// <para>这是"落后多少"的唯一直接指标。没有它，<c>Eligible=100000 / Selected=5000 / Cleared=5000</c>
    /// 这一行日志得靠人自己相减才知道还欠 95000 条，而按 24 小时一轮算要 19 天才能清完——
    /// 期间"保留 30 天"的策略实际上从未生效。</para>
    /// <para>为什么不再查一次库：<see cref="Eligible"/> 用的条件和本条记录完全一致（带 RawData 且早于 cutoff），
    /// <see cref="Cleared"/> 就是本轮从这批里去掉的条数，所以差值精确，且清理期间有 409 / 爬虫忙碌闸门挡着并发写入。
    /// 多一次 <c>COUNT(*)</c> 只是把同一件事再算一遍，还多一次全表扫。</para>
    /// <para>dry-run 时 <see cref="Cleared"/> 恒为 0，所以这里等于 <see cref="Eligible"/>：语义仍是
    /// "若按当前配置只跑这一轮，还剩多少没清"。</para>
    /// </remarks>
    public long Remaining { get; set; }

    /// <summary>
    /// Gets or sets 单条处理失败的记录数（坏文件、锁冲突等），不阻断整批.
    /// </summary>
    public int Failures { get; set; }

    /// <summary>
    /// Gets or sets 耗时（毫秒）.
    /// </summary>
    public long ElapsedMilliseconds { get; set; }
}