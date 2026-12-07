// CrawlerInterFaces/Interfaces/IApiResponseIndex.cs

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    /// <summary>
    /// 后台 API 捕获的跨页检索接口（对标 Scrapling 的 record_requests + network.search）.
    /// </summary>
    /// <remarks>
    /// 逐页读 <c>ExtractedData.apiResponses</c> 只能看"这一页抓到了什么"，
    /// 要跨页回答"哪个接口在哪几个页面出现过"就需要一份独立索引。
    /// 存储实现不支持时可以不实现该接口，调用方按可选能力处理。
    /// </remarks>
    public interface IApiResponseIndex
    {
        /// <summary>
        /// 按关键字检索已捕获的接口记录.
        /// </summary>
        /// <param name="query">关键字，同时匹配接口地址、页面地址与响应体摘要；为空表示不过滤.</param>
        /// <param name="pageHost">限定页面所属域名；为空表示不限.</param>
        /// <param name="limit">返回条数上限.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>按抓取时间倒序的索引条目.</returns>
        Task<IReadOnlyList<ApiResponseIndexEntry>> SearchApiResponsesAsync(
            string? query,
            string? pageHost,
            int limit,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// 用已落盘的 content 文件重建索引（用于回填旧数据或修复索引文件）.
        /// </summary>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>重建后的条目数.</returns>
        Task<int> RebuildApiIndexAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// 按保留策略重建索引：只把未过期的条目写回，超过条数上限时留最新的.
        /// </summary>
        /// <remarks>
        /// 不带保留策略的重建会把已清理但仍留在原始数据里的条目全部恢复，
        /// 所以"保留 30 天"要生效，回填也必须走这个重载.
        /// <paramref name="retention"/>.DryRun 为 true 时只返回保留后的条数，不改索引。
        /// </remarks>
        /// <param name="retention">保留参数；为 null 等价于全量重建.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>保留后写入（dryRun 时为预计写入）的条目数.</returns>
        Task<int> RebuildApiIndexAsync(ApiIndexPruneOptions? retention, CancellationToken cancellationToken = default);

        /// <summary>
        /// 按保留期与条数上限裁剪索引.
        /// </summary>
        /// <remarks>
        /// 索引是只增不改的派生表：每抓一页加几条，从不回收，长期跑会无限增长。
        /// 裁剪口径固定为"先按时间淘汰，再按条数留最新"，两个条件可单独使用.
        /// </remarks>
        /// <param name="options">清理参数.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>删除（dryRun 时为预计删除）的条目数.</returns>
        Task<int> PruneApiIndexAsync(ApiIndexPruneOptions options, CancellationToken cancellationToken = default);
    }
}