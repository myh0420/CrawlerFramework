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

    /// <summary>"重投中"样本的默认存活时间.</summary>
    /// <remarks>
    /// 重投是一次有时限的动作：调度器退避几十秒后就会重来。一条 URL 被重投、随后成功了，
    /// 它留在 <c>deferredRecent</c> 里不会自己消失 —— 面板上就变成"这一页还在重投中"的假象。
    /// 超过这个时长的样本不再进"当前重投中"的计数，只在"历史累计"里留下痕迹。
    /// </remarks>
    public static readonly TimeSpan DefaultDeferredTtl = TimeSpan.FromMinutes(10);

    private static readonly string[] KnownTypes = ErrorClassifier.AllTypes;

    private readonly ConcurrentDictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<RunFailureSample> recent = new();
    private readonly ConcurrentDictionary<string, int> deferredCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<RunFailureSample> deferredRecent = new();
    private long total;
    private long deferredTotal;
    private long deferredDropped;
    private long circuitOpenFinal;
    private DateTimeOffset sinceUtc = DateTimeOffset.UtcNow;

    /// <summary>
    /// 初始化 <see cref="RunFailureLedger"/> 类的新实例.
    /// </summary>
    /// <param name="deferredTtl">"重投中"样本的存活时间；为空时用 <see cref="DefaultDeferredTtl"/>.</param>
    public RunFailureLedger(TimeSpan? deferredTtl = null)
    {
        this.DeferredTtl = deferredTtl ?? DefaultDeferredTtl;
    }

    /// <summary>Gets "重投中"样本的存活时间.</summary>
    public TimeSpan DeferredTtl { get; }

    /// <summary>Gets 本进程（本轮）累计的终局失败总数.</summary>
    public long Total => Interlocked.Read(ref this.total);

    /// <summary>Gets 本进程（本轮）累计的"已重投、尚未终局"次数.</summary>
    /// <remarks>
    /// 这一栏存在的意义：一条 URL 重投后既不在成功里、也不在失败里，页面上就成了
    /// "处理数不动、失败数不动"的悬空条目。重投中的失败单独列出来，悬空就有了名字。
    /// </remarks>
    public long DeferredTotal => Interlocked.Read(ref this.deferredTotal);

    /// <summary>Gets 因样本队列满而被丢弃的"重投中"样本条数.</summary>
    /// <remarks>
    /// 队列只留最近 20 条，多出来的会被挤掉。挤掉多少必须单独记 ——
    /// 否则"最近重投中"只有 20 条，看起来就像总共只有 20 次重投。
    /// </remarks>
    public long DeferredDroppedTotal => Interlocked.Read(ref this.deferredDropped);

    /// <summary>
    /// Gets 终局那一跳其实是被熔断拦下的条数（这些 URL 的失败原因另按上一次真实请求记账）.
    /// </summary>
    /// <remarks>
    /// 真实链路里这条数很关键：一个 URL 一直失败 → 重投 → 期间的失败把域名熔断打开 →
    /// 最后一次尝试在<b>熔断预检</b>就被拦下、一次请求都没发。如果死信按这最后一次记，
    /// 账本上只会写"熔断跳过"，而它当初是 DNS 解析不了、还是连接被拒、还是超时，全丢了。
    /// 第 148 项实测：只放一条 DNS 失败的种子，最终死信就是"熔断跳过"。
    /// 所以这里把"最后被拦"和"死信类型"分开算：类型仍取上一次真实失败，这条数说明"它是怎么终结的"。
    /// </remarks>
    public long CircuitOpenFinalTotal => Interlocked.Read(ref this.circuitOpenFinal);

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
            // 队列超上限：丢最旧的一条，但把"被丢掉了"这件事记下来
            Interlocked.Increment(ref this.deferredDropped);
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

        // 熔断跳过不是"这一页为什么失败"的答案，它只是"最后一次没发出去"。
        // 同一个 URL 之前真打过的失败还留在 deferred 里，取那条才是原因（第 148 项实测的坑：
        // 只放一条 DNS 失败的种子，重投几次后域名熔断打开，最终死信就变成了"熔断跳过"）。
        if (string.Equals(normalized, ErrorClassifier.CircuitOpen, StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref this.circuitOpenFinal);

            var prior = this.FindLastRealFailureSample(url);
            if (prior != null)
            {
                normalized = prior.ErrorType;

                // 状态码只在这类错误"真的收到过响应"时才跟着搬：下载器异常路径会把 StatusCode
                // 兜底填成 500，搬过来就成了"域名解析失败 + 状态码 500"，比不写还糟。
                statusCode = HasRealHttpStatus(prior.ErrorType) ? prior.StatusCode : 0;
                errorMessage = $"（最后一次被熔断拦下、未发起请求；真实失败：{prior.Message ?? "—"}）";
            }
        }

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
    /// 这类错误有没有"真实的 HTTP 状态码"可言.
    /// </summary>
    /// <param name="errorType">错误类型名.</param>
    /// <returns>这个类型意味着请求已拿到响应时返回 true.</returns>
    /// <remarks>
    /// 第 148 项真机撞出来的：下载器异常路径把 <c>StatusCode</c> 兜底填成 500，
    /// 于是死信表里一条"域名解析失败"旁边写着 500 —— 看起来像站点返了 500，其实站点从没被访问过。
    /// 凡是一次请求都没拿到响应的类型（DNS/连接/TLS/超时/熔断/存储…），状态码一律按"没有"处理，页面显示 —。
    /// </remarks>
    internal static bool HasRealHttpStatus(string? errorType)
    {
        if (string.IsNullOrEmpty(errorType))
        {
            return false;
        }

        if (string.Equals(errorType, ErrorClassifier.AntiBot, StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorType, ErrorClassifier.RateLimited, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 这几个在 AllTypes 里是字面量（没有对应常量），状态码通常来自真实响应：
        // 普通 4xx/5xx、解析失败（拿到 200 的坏页面）、坏 gzip 之类、正文不足的空壳页。
        return string.Equals(errorType, "Http", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorType, "Parse", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorType, "Unknown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorType, "ContentInsufficient", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 找这个 URL 之前真实发起过请求的那次失败（新的优先）.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>找到时返回样本，否则 null.</returns>
    /// <remarks>
    /// 队列只留最近 20 条重投样本：批量抓取时更早的记录可能已经被挤掉。
    /// 找不到就退回"熔断跳过"照记 —— 那至少是一句真话，只是信息少了些。
    /// </remarks>
    private RunFailureSample? FindLastRealFailureSample(string url)
    {
        foreach (var sample in this.deferredRecent.Reverse())
        {
            if (string.Equals(sample.Url, url, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(sample.ErrorType, ErrorClassifier.CircuitOpen, StringComparison.OrdinalIgnoreCase))
            {
                return sample;
            }
        }

        return null;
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
    /// 取最近"重投中"样本（新的在后；只回存活时间内的）.
    /// </summary>
    /// <param name="take">最多取多少条.</param>
    /// <param name="now">当前时间（测试用；为空取 UTC 现在）.</param>
    /// <returns>样本列表.</returns>
    public IReadOnlyList<RunFailureSample> GetDeferredRecent(int take = 10, DateTimeOffset? now = null)
        => this.GetDeferredLive(now).Take(Math.Max(0, take)).ToList();

    /// <summary>
    /// 取仍然"算在重投中"的样本（未超过 <see cref="DeferredTtl"/> 的，新的在后）.
    /// </summary>
    /// <param name="now">当前时间（测试用；为空取 UTC 现在）.</param>
    /// <returns>样本列表.</returns>
    public IReadOnlyList<RunFailureSample> GetDeferredLive(DateTimeOffset? now = null)
    {
        var cutoff = (now ?? DateTimeOffset.UtcNow) - this.DeferredTtl;
        return this.deferredRecent.Reverse().Where(s => s.AtUtc >= cutoff).ToList();
    }

    /// <summary>
    /// 按存活时间把保留的样本分成"还在重投中"与"已超时"两组.
    /// </summary>
    /// <param name="now">当前时间（测试用；为空取 UTC 现在）.</param>
    /// <returns>(live, stale)：live 为存活时间内的条数，stale 为已超时的条数.</returns>
    public (int Live, int Stale) CountDeferredByAge(DateTimeOffset? now = null)
    {
        var cutoff = (now ?? DateTimeOffset.UtcNow) - this.DeferredTtl;
        var live = 0;
        var stale = 0;
        foreach (var sample in this.deferredRecent)
        {
            if (sample.AtUtc >= cutoff)
            {
                live++;
            }
            else
            {
                stale++;
            }
        }

        return (live, stale);
    }

    /// <summary>清空计数（新的抓取轮次开始时调用）.</summary>
    public void Reset()
    {
        this.counts.Clear();
        Interlocked.Exchange(ref this.total, 0);
        this.recent.Clear();
        this.deferredCounts.Clear();
        Interlocked.Exchange(ref this.deferredTotal, 0);
        Interlocked.Exchange(ref this.deferredDropped, 0);
        Interlocked.Exchange(ref this.circuitOpenFinal, 0);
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
    /// <c>ErrorClassifier.Classify</c> 推成 Parse，那是把"不许跟的跳转"记成"解析失败"。
    /// </remarks>
    internal static string NormalizeType(int statusCode, string? errorType, string? errorMessage)
    {
        // HttpStatus 只是"看状态码"的占位：当成明确类型会把 403 记成 Unknown
        if (!string.IsNullOrWhiteSpace(errorType) && !ErrorClassifier.IsStatusCodePlaceholder(errorType))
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
