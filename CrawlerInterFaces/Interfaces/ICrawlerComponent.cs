// <copyright file="ICrawlerComponent.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerInterFaces.Interfaces;
/// <summary>
/// 爬虫组件接口
/// </summary>  
public interface ICrawlerComponent
{
    /// <summary>
    /// 初始化组件
    /// </summary>
    Task InitializeAsync();
    /// <summary>
    /// 关闭组件
    /// </summary>  
    Task ShutdownAsync();
}
/// <summary>
/// 下载器组件接口
/// </summary>
public interface IDownloader : ICrawlerComponent
{
    /// <summary>
    /// 异步下载URL内容
    /// </summary>
    /// <param name="request">爬取请求</param>
    /// <returns>下载结果</returns>
    Task<DownloadResult> DownloadAsync(CrawlRequest request);
    /// <summary>
    /// 并发请求数
    /// </summary>
    int ConcurrentRequests { get; set; }
    /// <summary>
    /// 超时时间
    /// </summary>
    TimeSpan Timeout { get; set; }
}
/// <summary>
/// 解析器组件接口
/// </summary>
public interface IParser : ICrawlerComponent
{
    /// <summary>
    /// 异步解析下载结果
    /// </summary>
    /// <param name="downloadResult">下载结果</param>
    /// <returns>解析结果</returns>
    Task<ParseResult> ParseAsync(DownloadResult downloadResult);
    /// <summary>
    /// 添加内容提取器
    /// </summary>
    /// <param name="name">提取器名称</param>
    /// <param name="extractor">内容提取器</param>
    void AddExtractor(string name, IContentExtractor extractor);
}
/// <summary>
/// 调度器组件接口
/// </summary>
public interface IScheduler : ICrawlerComponent
{
    /// <summary>
    /// 异步添加爬取请求
    /// </summary>
    /// <param name="request">爬取请求</param>
    /// <returns>是否成功添加</returns>
    Task<bool> AddUrlAsync(CrawlRequest request);
    /// <summary>
    /// 异步添加多个爬取请求
    /// </summary>
    /// <param name="requests">爬取请求集合</param>
    /// <returns>成功添加的请求数量</returns>
    Task<int> AddUrlsAsync(IEnumerable<CrawlRequest> requests);
    /// <summary>
    /// 异步获取下一个爬取请求
    /// </summary>
    /// <returns>下一个爬取请求</returns>
    Task<CrawlRequest?> GetNextAsync();
    /// <summary>
    /// 标记请求处理成功，之后不再重复入队
    /// </summary>
    /// <param name="request">已处理完成的请求</param>
    Task CompleteAsync(CrawlRequest request);
    /// <summary>
    /// 标记请求处理失败，未超过重试上限时自动回到队列
    /// </summary>
    /// <param name="request">处理失败的请求</param>
    /// <param name="reason">失败原因</param>
    /// <param name="retryable">是否允许重试；确定性失败（如 HTTP 404）传 false 直接进死信</param>
    /// <returns>是否已重新入队等待重试</returns>
    Task<bool> FailAsync(CrawlRequest request, string reason, bool retryable = true);

    /// <summary>
    /// 上报某域名命中封禁（429 / 反爬拦截），调度器会对该域名整体退避而不是继续按原速率打
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="reason">封禁原因，用于日志</param>
    /// <param name="retryAfterSeconds">
    /// 站点在 <c>Retry-After</c> 里要求的等待秒数；没有该头传 null。
    /// 作为冷却时长的下限，与配置算出的冷却取较大者——站点说等 4 秒、我们按 2 秒回来，只会再挨一次 429。
    /// </param>
    void ReportDomainBlock(string domain, string reason, double? retryAfterSeconds = null);

    /// <summary>
    /// 上报某域名一次成功，累计到阈值后逐级解除退避
    /// </summary>
    /// <param name="domain">域名</param>
    void ReportDomainSuccess(string domain);

    /// <summary>
    /// 为某个域名设置最小请求间隔（覆盖默认 requestDelay）
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="delay">最小间隔</param>
    void SetDomainDelay(string domain, TimeSpan delay);

    /// <summary>
    /// 记录某域名"请求已实际发出"，限速的间隔基准按这一刻起算
    /// </summary>
    /// <param name="domain">域名</param>
    /// <remarks>
    /// 放行（出队拿到许可）与请求真正发出之间还夹着 robots 检查（首次会实打实下载一次
    /// /robots.txt）、反爬检查与地址校验。站点看到的是两次请求**发出**的间隔，
    /// 只按放行时刻计时会让实际间隔小于声明的 Crawl-delay。
    /// </remarks>
    Task RecordDomainDispatch(string domain);

    /// <summary>
    /// 为某个域名设置并发上限（覆盖默认值）
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="maxConcurrency">上限，小于等于 0 时按 1 处理</param>
    /// <remarks>
    /// 站点声明 <c>Crawl-delay</c> 时语义是"两次请求最小间隔"，并发跑就一定违反：
    /// 两个请求同时放行、几乎同时发出，间隔接近 0。这里给它单独上限定为 1。
    /// </remarks>
    void SetDomainMaxConcurrency(string domain, int maxConcurrency);

    /// <summary>
    /// 按本轮运行配置重置 URL 过滤规则（域名白名单 / 路径黑名单）
    /// </summary>
    /// <param name="allowedDomains">
    /// 允许的域名；空数组表示"不改动现有白名单"而不是"清空"——
    /// 请求体里没填这一项很常见，直接清空会把 appsettings 里配好的白名单抹掉.
    /// </param>
    /// <param name="blockedPatterns">阻止的正则模式；空数组同样表示不改动.</param>
    void ApplyUrlFilter(string[] allowedDomains, string[] blockedPatterns);

    /// <summary>
    /// 设置每域名并发上限（只影响没有单独设置过的域名）
    /// </summary>
    /// <param name="maxConcurrency">上限，小于等于 0 时按 1 处理</param>
    void SetPerDomainConcurrency(int maxConcurrency);

    /// <summary>
    /// 设置本轮最多接受的 URL 数（页数预算）
    /// </summary>
    /// <param name="maxPages">上限，小于等于 0 表示不限制</param>
    void SetMaxPages(int maxPages);

    /// <summary>
    /// 按本轮配置设置默认请求间隔（每域名最小间隔），只收紧不放松
    /// </summary>
    /// <param name="requested">请求体里的 requestDelay；小于等于 0 表示"没填"，沿用现值</param>
    /// <returns>实际生效的默认间隔</returns>
    /// <remarks>
    /// 以前请求体里的 requestDelay 只在站点 robots.txt 声明了 <c>Crawl-delay</c> 时才参与"取大"，
    /// 没声明就等于完全没限速。这里把它接到域名门控的默认间隔上，才是它字面上的意思。
    /// 只收紧不放松：限速是安全方向的约束，运行期把它放宽到比 appsettings 更松属于事故。
    /// </remarks>
    TimeSpan SetDefaultRequestDelay(TimeSpan requested);
    /// <summary>
    /// 等待队列中的请求数量
    /// </summary>
    int QueuedCount { get; }
    /// <summary>
    /// 已处理的请求数量
    /// </summary>
    int ProcessedCount { get; }
    /// <summary>
        /// 处理过程中的错误数量
        /// </summary>
        int ErrorCount { get; }

        /// <summary>
        /// 获取域名统计信息
        /// </summary>
        /// <returns>域名统计信息字典</returns>
        Task<IDictionary<string, DomainStatistics>> GetDomainStatisticsAsync();
    /// <summary>
    /// 记录域名的下载性能数据
    /// </summary>
    /// <param name="domain">域名</param>
    /// <param name="downloadTimeMs">下载时间（毫秒）</param>
    /// <param name="isSuccess">是否下载成功</param>
    void RecordDomainPerformance(string domain, long downloadTimeMs, bool isSuccess);

    /// <summary>
    /// 按本轮运行配置设置"每个 URL 的调度重投预算"
    /// </summary>
    /// <param name="maxRetries">
    /// 本轮允许的额外重投次数；null 表示没表态，沿用原来的 3 次。
    /// </param>
    /// <remarks>
    /// <para>
    /// 以前 <see cref="FailAsync"/> 判的是 <c>request.MaxRetries</c>，而那个字段只有构造默认值 3，
    /// 从来没有被配置写过：<c>retryPolicy.maxRetries=0</c> 只关掉下载器内部重试，调度器仍会重投 3 次，
    /// 同一个页面照样被打 4 次——用户按"0 就是不重试"理解必然对不上站点日志。
    /// </para>
    /// <para>
    /// 默认实现为空是为了不打断那些只实现部分能力的调度器（含测试里的 mock）：
    /// 不实现就维持旧行为，不会因为缺这个钩子编译不了。
    /// </para>
    /// </remarks>
    void ApplyRetryPolicy(int? maxRetries)
    {
    }

    /// <summary>
    /// 清掉上一轮遗留的 URL 状态、队列残留与页数预算，让新一轮从干净状态开始
    /// </summary>
    /// <remarks>
    /// <para>
    /// 不清理的后果是"点了开始、什么都不抓、还报已启动"：<see cref="AddUrlAsync"/> 见到
    /// <c>_urlStates</c> 里已有该 URL（Done / Failed）就直接拒收，而上一轮的记录一直在。
    /// 同一进程里"停止 → 改配置 → 再开始"必然踩到，且面板只显示"已启动、0 条"。
    /// </para>
    /// <para>
    /// 去重的 <c>duplicateTracker</c> 早有同样的"单轮语义"清理（<c>CrawlerEngine.StartAsync</c> 里），
    /// 这里补的是调度器这一半。默认实现为空：不实现就维持旧行为。
    /// </para>
    /// </remarks>
    void ResetRunState()
    {
    }
}

//public interface IStorage : ICrawlerComponent
//{
//    Task SaveContentAsync(CrawlResult result);
//    Task SaveMetadataAsync(CrawlMetadata metadata);
//}