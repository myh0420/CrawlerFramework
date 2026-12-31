// <copyright file="IRetryPolicySink.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// 这一轮该等多久再重试.
    /// </summary>
    /// <param name="InitialDelay">
    /// 第一次重试前的基础等待；<c>null</c> = 没表态，按错误类型取基数（网络 2s / 超时 5s / 反爬 10s / 其余 3s）.
    /// </param>
    /// <param name="Multiplier">
    /// 每次重试的放大倍数；<c>null</c> = 没表态，用实际实现的 1.5.
    /// </param>
    /// <param name="MaxDelay">
    /// 单次等待的上限；<c>null</c> = 没表态，用实际实现的 60 秒.
    /// </param>
    /// <remarks>
    /// 这三个字段以前在 <c>RetryPolicy</c> 里写着 1s / 2.0 / 5min，但**没有任何代码读过它们**：
    /// 下载器的重试等待来自 <c>ErrorHandlingService.GetRecommendedDelay</c>，那是一段
    /// 写死的"错误类型基数 × 1.5^重试次数，60 秒封顶"。
    /// 于是配置把 initialDelay 调成 1 秒也毫无作用，实测第一次重试仍等 4.5 秒（3 × 1.5）。
    /// 现在把真实实现的默认值当成"没表态"的答案，显式写才生效 ——
    /// 这样接上之后，不写请求体的部署行为与升级前完全一致。
    /// </remarks>
    public sealed record RetryBackoff(
        TimeSpan? InitialDelay = null,
        double? Multiplier = null,
        TimeSpan? MaxDelay = null)
    {
        /// <summary>
        /// Gets 完全没表态的一组值（全部沿用实际实现的默认）.
        /// </summary>
        public static RetryBackoff Default { get; } = new();

        /// <summary>
        /// Gets a value indicating whether 三个字段都没表态.
        /// </summary>
        public bool IsEmpty => this.InitialDelay is null && this.Multiplier is null && this.MaxDelay is null;
    }

    /// <summary>
    /// 本轮的重试设置.
    /// </summary>
    /// <param name="MaxRetries">
    /// 最大重试次数（0 = 只打一次，不再重试）；<c>null</c> 表示请求体没表态，沿用当前值.
    /// </param>
    /// <param name="Backoff">本轮的退避参数；<c>null</c> 等同全都没表态.</param>
    /// <param name="RetryableStatusCodes">
    /// 本轮的可重试状态码白名单；<c>null</c> 表示请求体没表态（沿用配置里的那份）。
    /// 空白名单数组是<b>有表态</b>：它的含义是「退回黑名单判据」，与「没表态」同效，
    /// 见 <c>HttpStatusPolicy.IsRetryable</c> 的说明.
    /// </param>
    /// <remarks>
    /// 第 85 项把 <c>RetryableStatusCodes</c> 接进来了。之前它是 <c>RetryPolicy</c> 里最后一个
    /// 「写了不生效」的字段：判据一直是 <c>HttpStatusPolicy</c> 的黑名单
    /// （400/404/405/410/413/422 不重试），而配置给的是白名单语义，两者在 403、451 上结论相反，
    /// 所以没有直接接 —— 接了就会让「什么都不改」的部署在升级后把 403 的重试能力丢掉。
    /// 现在两端一起改：配置默认值改成空数组（没表态 = 黑名单），显式写了才按白名单。
    /// </remarks>
    public sealed record RunRetryOptions(
        int? MaxRetries,
        RetryBackoff? Backoff = null,
        IReadOnlyList<string>? RetryableStatusCodes = null);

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

    /// <summary>
    /// 接收本轮取消令牌的接口.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 第 129 项：<c>stop</c> 以前停在"发出取消信号"，而真正会长时间阻塞的地方
    /// 是<b>重试退避的等待</b> —— 下载器内循环与重试策略内部各有一个不带令牌的
    /// <c>Task.Delay</c>。令牌发出去对它们无效，只能等生命周期那段 30 秒兜底，
    /// 实测一次 stop 要 21.2 秒（方案记录 70 秒，取决于当时有几个 worker 正在退避）。
    /// </para>
    /// <para>
    /// 不加 <c>CancellationToken</c> 参数到 <c>IDownloader.DownloadAsync</c>，是因为那要改全部实现
    /// （无头兜底 / 控制台入口 / 测试夹具）。用"运行态注入"这种与 <see cref="IRetryPolicySink"/>
    /// 完全相同的模式，未注入时是 <see cref="System.Threading.CancellationToken.None"/>，
    /// 行为与升级前逐字一致，回滚零风险。
    /// </para>
    /// </remarks>
    public interface IRunCancellationSink
    {
        /// <summary>
        /// 注入本轮取消令牌；不调用（或传 <see cref="System.Threading.CancellationToken.None"/>）即恢复历史行为.
        /// </summary>
        /// <param name="token">本轮取消令牌.</param>
        void ApplyRunCancellationToken(System.Threading.CancellationToken token);
    }
}
