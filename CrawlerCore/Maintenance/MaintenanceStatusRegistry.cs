// <copyright file="MaintenanceStatusRegistry.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Maintenance;

/// <summary>
/// 后台维护任务的运行状态登记表：写的人少、读的人多，读到的永远是完整快照.
/// </summary>
/// <remarks>
/// <para>为什么需要它：三个定时维护任务（RawData 清理 / 内容块回收 / 接口索引裁剪）跑完只往日志写一行。
/// 想知道"它昨晚到底跑了吗、跑成没跑成、还欠多少、下次什么时候"就只能翻日志文件。把结论放到
/// <c>/status</c> 里，一次请求就能回答，且和日志同源（都是这一轮的返回值）。</para>
/// <para>并发形态：三个 <see cref="Microsoft.Extensions.Hosting.BackgroundService"/> 各写各的键，
/// 读方是 HTTP 请求。这里用一把锁保护字典，写入时替换整条不可变记录（<see cref="MaintenanceRunStatus"/>
/// 是 record），读时复制出一份字典——不做无锁的动态结构，因为 QPS 只有个位数，
/// 而"读到半新半旧的状态"是这类面板最讨厌的故障。</para>
/// </remarks>
public sealed class MaintenanceStatusRegistry
{
    /// <summary>
    /// 历史 RawData 清理的任务标识.
    /// </summary>
    public const string RawDataCleanup = "rawDataCleanup";

    /// <summary>
    /// 内容块（blob）回收的任务标识.
    /// </summary>
    public const string BlobGc = "blobGc";

    /// <summary>
    /// 接口索引裁剪的任务标识.
    /// </summary>
    public const string ApiIndexRetention = "apiIndexRetention";

    private readonly object gate = new();
    private readonly Dictionary<string, MaintenanceRunStatus> states = new(StringComparer.Ordinal);

    /// <summary>
    /// 记录任务的启用状态与后端支持情况（任务启动时调用一次）.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <param name="enabled">是否启用.</param>
    /// <param name="unsupported">后端不支持时的说明；支持时传 null.</param>
    /// <param name="note">当前配置下"不会发生什么"的说明（例如 <c>enabled=false</c> 时上限不生效）；没有就传 null.</param>
    public void Configure(string task, bool enabled, string? unsupported = null, string? note = null)
    {
        this.Mutate(
            task,
            current =>
            {
                // 不支持的任务不会有下一轮，把上一次的运行信息也一起清掉，免得留下矛盾的读数
                if (unsupported != null)
                {
                    return new MaintenanceRunStatus
                    {
                        Task = task,
                        Enabled = false,
                        Unsupported = unsupported,
                        Outcome = MaintenanceOutcomes.Unsupported,
                        Note = note,
                    };
                }

                return current with
                {
                    Enabled = enabled,
                    Unsupported = null,
                    Outcome = enabled ? current.Outcome : MaintenanceOutcomes.Disabled,
                    NextRunAt = enabled ? current.NextRunAt : null,
                    Note = note,
                };
            });
    }

    /// <summary>
    /// 记录一轮"跳过"（爬虫正在跑，维护任务让路）.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <param name="skipReason">跳过原因，例如 <c>crawlerBusy</c>.</param>
    /// <param name="nextRunAt">下一轮的 UTC 时间.</param>
    public void MarkSkipped(string task, string skipReason, DateTimeOffset nextRunAt)
    {
        this.Record(task, MaintenanceOutcomes.Skipped, skipReason, null, null, nextRunAt);
    }

    /// <summary>
    /// 记录一轮正常完成.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <param name="counters">本轮计数；没有数字可报时传 null.</param>
    /// <param name="nextRunAt">下一轮的 UTC 时间.</param>
    public void MarkCompleted(string task, IReadOnlyDictionary<string, long>? counters, DateTimeOffset nextRunAt)
    {
        this.Record(task, MaintenanceOutcomes.Ok, null, null, counters, nextRunAt);
    }

    /// <summary>
    /// 记录一轮失败（真故障，等下一轮重试）.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <param name="error">简短错误消息.</param>
    /// <param name="nextRunAt">下一轮的 UTC 时间.</param>
    public void MarkFailed(string task, string error, DateTimeOffset nextRunAt)
    {
        this.Record(task, MaintenanceOutcomes.Failed, null, error, null, nextRunAt);
    }

    /// <summary>
    /// 记录一轮被保护性拒绝（引用集不可信等：重试无意义，必须人去判断）.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <param name="reason">被拒绝的原因.</param>
    /// <param name="nextRunAt">下一轮的 UTC 时间.</param>
    public void MarkBlocked(string task, string reason, DateTimeOffset nextRunAt)
    {
        this.Record(task, MaintenanceOutcomes.Blocked, null, reason, null, nextRunAt);
    }

    /// <summary>
    /// 取一个任务的状态；没有记录时返回"从未运行"的空状态.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <returns>状态快照.</returns>
    public MaintenanceRunStatus Get(string task)
    {
        lock (this.gate)
        {
            return this.states.TryGetValue(task, out var state)
                ? state
                : new MaintenanceRunStatus { Task = task };
        }
    }

    /// <summary>
    /// 取所有已登记任务的状态（复制一份，调用方随意持有）.
    /// </summary>
    /// <returns>任务标识到状态的字典；没有任务登记过时是空字典而不是 null.</returns>
    public IReadOnlyDictionary<string, MaintenanceRunStatus> Snapshot()
    {
        lock (this.gate)
        {
            return new Dictionary<string, MaintenanceRunStatus>(this.states, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// 统一的写入路径：锁内读旧值、算新值、替换.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <param name="mutate">基于旧值算新值.</param>
    private void Mutate(string task, Func<MaintenanceRunStatus, MaintenanceRunStatus> mutate)
    {
        lock (this.gate)
        {
            var current = this.states.TryGetValue(task, out var existing)
                ? existing
                : new MaintenanceRunStatus { Task = task };
            this.states[task] = mutate(current) with { Task = task };
        }
    }

    /// <summary>
    /// 一轮运行的统一记录：时间戳在这里打，调用方只管结果.
    /// </summary>
    /// <param name="task">任务标识.</param>
    /// <param name="outcome">结果.</param>
    /// <param name="skipReason">跳过原因.</param>
    /// <param name="error">错误消息.</param>
    /// <param name="counters">本轮计数.</param>
    /// <param name="nextRunAt">下一轮时间.</param>
    private void Record(
        string task,
        string outcome,
        string? skipReason,
        string? error,
        IReadOnlyDictionary<string, long>? counters,
        DateTimeOffset nextRunAt)
    {
        var now = DateTimeOffset.UtcNow;
        this.Mutate(
            task,
            current => current with
            {
                LastRunAt = now,
                Outcome = outcome,
                SkipReason = skipReason,
                Error = error,
                Counters = counters,
                NextRunAt = nextRunAt,
            });
    }
}
