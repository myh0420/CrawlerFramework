// CrawlerEntity/Models/CrawlErrorSummary.cs
namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 某一类错误的计数。
/// </summary>
/// <param name="ErrorType">错误类型：Network/AntiBot/Timeout/Http/Parse/Unknown。</param>
/// <param name="Count">数量。</param>
public sealed record CrawlErrorBucket(string ErrorType, int Count);

/// <summary>
/// 错误汇总：总量、错误量、按类型分布。
/// </summary>
public sealed class CrawlErrorSummary
{
    /// <summary>Gets 处理过的 URL 总数.</summary>
    public long TotalProcessed { get; init; }

    /// <summary>Gets 失败总数.</summary>
    public long TotalErrors { get; init; }

    /// <summary>Gets 按错误类型的分布（只含非零项，按数量降序）.</summary>
    public IReadOnlyList<CrawlErrorBucket> Distribution { get; init; } = [];

    /// <summary>Gets 错误率（百分比）.</summary>
    public double ErrorRate => this.TotalProcessed > 0 ? (double)this.TotalErrors / this.TotalProcessed * 100d : 0d;

    /// <summary>
    /// 由“错误类型 → 数量”的字典构造汇总，自动过滤零项并按数量降序.
    /// </summary>
    /// <param name="totalProcessed">处理总数.</param>
    /// <param name="buckets">分类计数.</param>
    /// <returns>汇总.</returns>
    public static CrawlErrorSummary FromBuckets(long totalProcessed, IEnumerable<KeyValuePair<string, int>> buckets)
    {
        var distribution = buckets
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new CrawlErrorBucket(kv.Key, kv.Value))
            .ToList();

        return new CrawlErrorSummary
        {
            TotalProcessed = totalProcessed,
            TotalErrors = distribution.Sum(b => b.Count),
            Distribution = distribution,
        };
    }
}

/// <summary>
/// 错误分类：把状态码与错误文案映射成稳定的错误类型，供存储层聚合与监控页展示共用。
/// </summary>
public static class ErrorClassifier
{
    /// <summary>
    /// 分类。
    /// </summary>
    /// <param name="statusCode">HTTP 状态码，0 表示没拿到响应.</param>
    /// <param name="errorMessage">错误信息（可空）.</param>
    /// <returns>错误类型.</returns>
    public static string Classify(int statusCode, string? errorMessage)
    {
        return statusCode switch
        {
            0 => "Network",
            403 or 429 => "AntiBot",
            408 or 504 => "Timeout",
            >= 400 => "Http",
            _ => string.IsNullOrEmpty(errorMessage) ? "Unknown" : "Parse",
        };
    }

    /// <summary>
    /// 所有可能的错误类型（用于分布表补零，保证前端图例稳定）.
    /// </summary>
    /// <remarks>
    /// ContentInsufficient 不是 HTTP 失败，而是“HTTP 成功但只拿到 JS 空壳页”；
    /// 放在这里是为了让它出现在分布图里，而不是被算成成功内容。
    /// RateLimited 是下载器对 429 给出的明确类型（AdvancedDownloader 里写死），
    /// 不放进来就会被归成 Unknown —— 429 在统计里显示“未知”等于没做可见化。
    /// Storage 是存储阶段失败的类型名（磁盘/句柄/后端超时），同样必须能露出来。
    /// </remarks>
    public static readonly string[] AllTypes =
        ["Network", "AntiBot", "Timeout", "Http", "Parse", "Unknown", "ContentInsufficient", "RateLimited", "Storage"];
}