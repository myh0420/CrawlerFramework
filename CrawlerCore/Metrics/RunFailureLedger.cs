// CrawlerCore/Metrics/RunFailureLedger.cs
namespace CrawlerFramework.CrawlerCore.Metrics;

using System.Collections.Concurrent;
using CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 一条运行期失败样本（最近若干条，供面板定位"失败的是什么页面"）.
/// </summary>
public sealed class RunFailureSample
{
    /// <summary>Gets 发生时间（UTC）.</summary>
    public DateTimeOffset AtUtc { get; init; }

    /// <summary>Gets URL.</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>Gets HTTP 状态码，0 表示没拿到响应.</summary>
    public int StatusCode { get; init; }

    /// <summary>Gets 归一化后的错误类型.</summary>
    public string ErrorType { get; init; } = "Unknown";

    /// <summary>Gets 错误信息.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// 运行期失败账本：只记**进了死信**的终局失败（重试中途的不记，一条 URL 只记一次）.
/// </summary>
/// <remarks>
/// <para>
/// 存在的理由：`/api/Monitor/errors/statistics` 的数字来自存储层，而下载失败、解析失败这类终局失败
/// 从来不会落库 —— 于是反爬拦截明明发生了，页面上 `antiBotErrors` 仍是 0。
/// 这个账本把这些"看得见日志、看不见数字"的失败按类型记在内存里，面板把它们与历史计数并列展示，
/// 而不是相加：两者的口径不同（一个"已落库记录"，一个"本进程死信"），混成一个数才是新的撒谎。
/// </para>
/// <para>
/// 线程安全：爬虫多 worker 并发写入，计数用 <see cref="ConcurrentDictionary{TKey,TValue}"/>，
/// 最近样本用有界队列（超出上限丢最旧的）.
/// </para>
/// </remarks>
public sealed class RunFailureLedger
{
    /// <summary>最近失败样本的保留条数.</summary>
    public const int MaxRecentSamples = 50;

    /// <summary>最近"重投中"样本的保留条数.</summary>
    public const int MaxDeferredSamples = 20;

    private static readonly string[] KnownTypes = ErrorClassifier.AllTypes;

    private readonly ConcurrentDictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<RunFailureSample> recent = new();
    private readonly ConcurrentDictionary<string, int> deferredCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<RunFailureSample> deferredRecent = new();
    private long total;
    private long deferredTotal;
    private DateTimeOffset sinceUtc = DateTimeOffset.UtcNow;

    /// <summary>Gets 本进程（本轮）累计的终局失败总数.</summary>
    public long Total => Interlocked.Read(ref this.total);

    /// <summary>Gets 本进程（本轮）累计的"已重投、尚未终局"次数.</summary>
    /// <remarks>
    /// 这一栏存在的意义：一条 URL 重投后既不在成功里、也不在失败里，页面上就成了
    /// "处理数不动、失败数不动"的悬空条目。重投中的失败单独列出来，悬空就有了名字。
    /// </remarks>
    public long DeferredTotal => Interlocked.Read(ref this.deferredTotal);

    /// <summary>Gets 计数起点（最近一次 <see cref="Reset"/> 的时间）.</summary>
    public DateTimeOffset SinceUtc => this.sinceUtc;

    /// <summary>
    /// 记一条"已重投、尚未终局"的失败.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <param name="statusCode">HTTP 状态码（0 表示没拿到响应）.</param>
    /// <param name="errorType">下载器/解析器给的错误类型（可空）.</param>
    /// <param name="errorMessage">错误信息（可空）.</param>
    public void RecordDeferred(string url, int statusCode, string? errorType, string? errorMessage)
    {
        var normalized = NormalizeType(statusCode, errorType, errorMessage);

        this.deferredCounts.AddOrUpdate(normalized, 1, static (_, existing) => existing + 1);
        Interlocked.Increment(ref this.deferredTotal);

        this.deferredRecent.Enqueue(new RunFailureSample
        {
            AtUtc = DateTimeOffset.UtcNow,
            Url = url,
            StatusCode = statusCode,
            ErrorType = normalized,
            Message = errorMessage,
        });
        while (this.deferredRecent.Count > MaxDeferredSamples && this.deferredRecent.TryDequeue(out _))
        {
            // 队列超上限：丢最旧的一条
        }
    }

    /// <summary>
    /// 记一条终局失败.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <param name="statusCode">HTTP 状态码（0 表示没拿到响应）.</param>
    /// <param name="errorType">下载器/解析器给的错误类型（可空）.</param>
    /// <param name="errorMessage">错误信息（可空）.</param>
    public void Record(string url, int statusCode, string? errorType, string? errorMessage)
    {
        var normalized = NormalizeType(statusCode, errorType, errorMessage);

        this.counts.AddOrUpdate(normalized, 1, static (_, existing) => existing + 1);
        Interlocked.Increment(ref this.total);

        this.recent.Enqueue(new RunFailureSample
        {
            AtUtc = DateTimeOffset.UtcNow,
            Url = url,
            StatusCode = statusCode,
            ErrorType = normalized,
            Message = errorMessage,
        });
        while (this.recent.Count > MaxRecentSamples && this.recent.TryDequeue(out _))
        {
            // 队列超上限：丢最旧的一条，保留最近现场
        }
    }

    /// <summary>
    /// 取按类型的计数快照（不含零项）.
    /// </summary>
    /// <returns>类型 → 条数.</returns>
    public IReadOnlyDictionary<string, int> GetCounts()
        => new Dictionary<string, int>(this.counts, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 取最近失败样本（新的在后）.
    /// </summary>
    /// <param name="take">最多取多少条.</param>
    /// <returns>样本列表.</returns>
    public IReadOnlyList<RunFailureSample> GetRecent(int take = 10)
        => this.recent.Reverse().Take(Math.Max(0, take)).ToList();

    /// <summary>
    /// 取"重投中"按类型的计数快照（不含零项）.
    /// </summary>
    /// <returns>类型 → 次数.</returns>
    public IReadOnlyDictionary<string, int> GetDeferredCounts()
        => new Dictionary<string, int>(this.deferredCounts, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 取最近"重投中"样本（新的在后）.
    /// </summary>
    /// <param name="take">最多取多少条.</param>
    /// <returns>样本列表.</returns>
    public IReadOnlyList<RunFailureSample> GetDeferredRecent(int take = 10)
        => this.deferredRecent.Reverse().Take(Math.Max(0, take)).ToList();

    /// <summary>清空计数（新的抓取轮次开始时调用）.</summary>
    public void Reset()
    {
        this.counts.Clear();
        Interlocked.Exchange(ref this.total, 0);
        this.recent.Clear();
        this.deferredCounts.Clear();
        Interlocked.Exchange(ref this.deferredTotal, 0);
        this.deferredRecent.Clear();
        this.sinceUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// 归一化错误类型：明确且在白名单里的直接用，明确但不在白名单里的归 Unknown，
    /// 没给类型时才按状态码/文案推断.
    /// </summary>
    /// <param name="statusCode">HTTP 状态码.</param>
    /// <param name="errorType">原始错误类型.</param>
    /// <param name="errorMessage">错误信息.</param>
    /// <returns>归一化后的类型名.</returns>
    /// <remarks>
    /// 不能用"推断"去顶掉一个明确的类型：`ErrorType=Redirect`（跳转链被拒）配 302 会被
    /// <see cref="ErrorClassifier.Classify"/> 推成 Parse，那是把"不许跟的跳转"记成"解析失败"。
    /// </remarks>
    internal static string NormalizeType(int statusCode, string? errorType, string? errorMessage)
    {
        if (!string.IsNullOrWhiteSpace(errorType))
        {
            foreach (var known in KnownTypes)
            {
                if (string.Equals(known, errorType, StringComparison.OrdinalIgnoreCase))
                {
                    return known;
                }
            }

            return "Unknown";
        }

        return ErrorClassifier.Classify(statusCode, errorMessage);
    }
}
