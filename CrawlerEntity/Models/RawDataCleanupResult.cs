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
    /// Gets or sets 单条处理失败的记录数（坏文件、锁冲突等），不阻断整批.
    /// </summary>
    public int Failures { get; set; }

    /// <summary>
    /// Gets or sets 耗时（毫秒）.
    /// </summary>
    public long ElapsedMilliseconds { get; set; }
}