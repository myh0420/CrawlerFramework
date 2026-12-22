// <copyright file="MaintenanceRunStatus.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Maintenance;

/// <summary>
/// 一个后台维护任务的运行状态快照：策略开没开、上次跑成没跑成、下次什么时候跑.
/// </summary>
/// <remarks>
/// <para>这是**进程内**状态，重启即回到"未知"（<see cref="LastRunAt"/> 为 null）。刻意不落盘：</para>
/// <list type="bullet">
/// <item>重启后"上次运行"其实不是本进程干的，报出来等于把上一版的结论当成本版的事实，
/// 与"快照当查询结果"是同一类口径错误。</item>
/// <item>要留痕有日志，日志本来就有时间戳；把运行状态再写一份文件只是多一个会不同步的副本。</item>
/// </list>
/// <para>所有时间都是 UTC 表示（序列化带 <c>+00:00</c> 偏移），字段名不加 Utc 后缀，
/// 免得和 <c>DownloadedAt</c> 这类本地时间混在一起看不出差别。</para>
/// </remarks>
public sealed record MaintenanceRunStatus
{
    /// <summary>
    /// Gets 任务标识（<c>rawDataCleanup</c> / <c>blobGc</c> / <c>apiIndexRetention</c>）.
    /// </summary>
    public string Task { get; init; } = string.Empty;

    /// <summary>
    /// Gets a value indicating whether 当前配置下这个任务被启用（本进程读到的那一份）.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Gets 当前后端不支持该任务时的说明（例如存储类型名）；支持时为 null.
    /// </summary>
    /// <remarks>
    /// 和"配置里关了"必须分开：一个是后端能力缺失，一个是人的选择，看到 <c>outcome=disabled</c>
    /// 时的下一步动作完全不同——前者要换存储，后者要改配置。
    /// </remarks>
    public string? Unsupported { get; init; }

    /// <summary>
    /// Gets 当前配置下"不会发生什么"的说明；没有需要提醒的语义时为 null.
    /// </summary>
    /// <remarks>
    /// <para><see cref="Enabled"/> 只回答"开关开了吗"，回答不了"开了会怎样"。两个典型例子：</para>
    /// <list type="bullet">
    /// <item><c>enabled=false</c> 时，<c>MaxEntries</c> / <c>RetentionDays</c> 一个都不生效，索引会一直长——
    /// 但面板上只看到 <c>outcome=disabled</c>，容易以为"配了上限就有人管"。</item>
    /// <item><c>enabled=true</c> + <c>dryRun=true</c> 时会跑、会算、会报数，但**一条都不删**，
    /// 看到 <c>counters.cleared=120</c> 的人很容易以为已经清掉了 120 条。</item>
    /// </list>
    /// <para>所以把结论直接写在状态里，而不是让人去把两个布尔值和一份配置在脑子里合起来算。</para>
    /// </remarks>
    public string? Note { get; init; }

    /// <summary>
    /// Gets 上一次真正开跑的 UTC 时间；从未跑过（未启用/不支持/刚启动）时为 null.
    /// </summary>
    public DateTimeOffset? LastRunAt { get; init; }

    /// <summary>
    /// Gets 上一次的结果：<c>ok</c> / <c>skipped</c> / <c>failed</c> / <c>blocked</c> /
    /// <c>disabled</c> / <c>unsupported</c>；从未跑过时为 null.
    /// </summary>
    /// <remarks>
    /// <c>blocked</c> 与 <c>failed</c> 分开：blob 回收被"引用集不可信"拦下是保护性拒绝，
    /// 重试多少次都一样，得人去判断；真故障才值得等下一轮。
    /// </remarks>
    public string? Outcome { get; init; }

    /// <summary>
    /// Gets 跳过原因（目前只有 <c>crawlerBusy</c>）；没跳过时为 null.
    /// </summary>
    public string? SkipReason { get; init; }

    /// <summary>
    /// Gets 失败或被拦截时的简短消息；不带堆栈（堆栈在日志里）.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Gets 上一轮的计数（各任务字段不同，见 README）；没有数字可报时为 null.
    /// </summary>
    public IReadOnlyDictionary<string, long>? Counters { get; init; }

    /// <summary>
    /// Gets 下一次预计开跑的 UTC 时间；任务未启用/不支持时为 null.
    /// </summary>
    /// <remarks>
    /// 这是**估算**：失败后按 10 分钟重试、正常按 <c>IntervalHours</c>，读取配置的循环每轮都会重算，
    /// 所以运维改完配置后这个值会跟着变，不需要重启来"生效"。
    /// </remarks>
    public DateTimeOffset? NextRunAt { get; init; }
}
