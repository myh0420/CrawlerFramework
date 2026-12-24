// <copyright file="IDownloadPolicySink.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 下载层的两项"按轮可改"策略：是否保留原始字节、是否声明压缩.
    /// </summary>
    /// <param name="IncludeRawData">是否保留原始字节；<c>null</c> 表示请求体没表态，沿用当前值.</param>
    /// <param name="EnableCompression">是否在请求里声明 <c>Accept-Encoding</c>；<c>null</c> 表示沿用当前值.</param>
    /// <remarks>
    /// 两个字段都是可空的：请求体里 <c>includeRawData</c> 的 CLR 默认值是 <c>false</c>，
    /// 但"运维没写"不等于"运维要求不保留"。若把 <c>false</c> 当成明确指令，一次
    /// <c>control/start</c> 就会把 appsettings 里配好的原始字节保留悄悄关掉 —— 而这恰恰
    /// 是排障时最想要的东西。压缩同理：没写就是沿用，不是"关掉".
    /// </remarks>
    public sealed record RunDownloadPolicyOptions(bool? IncludeRawData, bool? EnableCompression);

    /// <summary>
    /// 接收本轮下载策略的接口.
    /// </summary>
    /// <remarks>
    /// 为什么要有这个接口：<c>includeRawData</c> / <c>enableCompression</c> 两个字段以前
    /// 只存在于请求体与审计表的 <c>Ignored</c> 里 —— 真正决定行为的是 DI 时的
    /// <see cref="DownloadsConfig.IncludeRawData"/> 与下载器里一行写死的
    /// <c>Accept-Encoding: gzip, deflate, br</c>。于是"这轮我想留着原始字节便于比对"
    /// 写进请求体不生效，而界面/日志也不会说它没生效。
    /// 与其它 sink 一样，注入到 <c>IDownloader</c> 上的是装饰器，
    /// <c>HeadlessFallbackDownloader</c> 必须实现并转发，否则开关停在壳这一层.
    /// </remarks>
    public interface IDownloadPolicySink
    {
        /// <summary>
        /// 应用本轮下载策略.
        /// </summary>
        /// <param name="options">本轮策略.</param>
        void ApplyDownloadPolicy(RunDownloadPolicyOptions options);
    }
}
