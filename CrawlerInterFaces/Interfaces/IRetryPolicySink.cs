// <copyright file="IRetryPolicySink.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    /// <summary>
    /// 本轮的重试次数设置.
    /// </summary>
    /// <param name="MaxRetries">
    /// 最大重试次数（0 = 只打一次，不再重试）；<c>null</c> 表示请求体没表态，沿用当前值.
    /// </param>
    /// <remarks>
    /// 只有一个字段，是因为 <c>RetryPolicy</c> 的另外四个子字段
    /// （<c>InitialDelay</c> / <c>BackoffMultiplier</c> / <c>MaxDelay</c> / <c>RetryableStatusCodes</c>）
    /// 在下载器里**没有消费者**：退避延迟由 <c>AdaptiveRetryStrategy</c> 按域名状态自己算，
    /// 可重试状态码由 <c>HttpStatusPolicy</c> 决定。把它们一起"接线"只会造出四个
    /// "改了不生效"的新字段，所以它们被显式列进 <c>RunConfigAudit.PartiallyApplied</c>。
    /// </remarks>
    public sealed record RunRetryOptions(int? MaxRetries);

    /// <summary>
    /// 接收本轮重试设置的接口.
    /// </summary>
    /// <remarks>
    /// 为什么要有这个接口：下载器构造函数把整份 <c>AdvancedCrawlConfiguration</c> 存成了
    /// <c>this.config</c>，重试循环写的是 <c>while (retryCount &lt;= this.config.RetryPolicy.MaxRetries)</c>。
    /// 那份 config 是 DI 启动时装配的，<c>control/start</c> 换进来的请求体到不了这里 ——
    /// 于是"这一轮我只想打一次，别重试"写进 body 完全无效，站点该被多打几次还是几次。
    /// </remarks>
    public interface IRetryPolicySink
    {
        /// <summary>
        /// 应用本轮重试设置.
        /// </summary>
        /// <param name="options">本轮设置.</param>
        void ApplyRetryPolicy(RunRetryOptions options);
    }
}
