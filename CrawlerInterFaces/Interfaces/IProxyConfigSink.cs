// <copyright file="IProxyConfigSink.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    using System.Collections.Generic;
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 一轮运行要用的代理设置.
    /// </summary>
    /// <param name="Enabled">
    /// 是否启用代理；<c>null</c> 表示请求体里没写 <c>proxySettings.enabled</c>，沿用当前设置.
    /// </param>
    /// <param name="ProxyUrls">代理地址列表（只有 <paramref name="Enabled"/> 为 true 时才参与替换）.</param>
    /// <param name="Strategy">代理轮换策略.</param>
    /// <remarks>
    /// <see cref="Enabled"/> 用可空类型是为了区分"没填"和"明确关闭"：
    /// 请求体只写 <c>seedUrls</c> 时，<c>enabled</c> 的默认 false 不能把 appsettings 里配好的代理一并关掉。
    /// </remarks>
    public sealed record RunProxyOptions(
        bool? Enabled,
        IReadOnlyList<string> ProxyUrls,
        ProxyRotationStrategy Strategy);

    /// <summary>
    /// 能接收"本轮代理设置"的下载器.
    /// </summary>
    /// <remarks>
    /// 为什么要这个接口：<c>proxySettings</c> 过去唯一的消费点是 <c>AdvancedDownloader</c> 的构造函数，
    /// 而构造发生在 DI 启动时、手里是 appsettings 那份配置；<c>control/start</c> 的请求体换不来新的下载器实例，
    /// 于是请求体里的 <c>enabled</c> / <c>proxyUrls</c> / <c>rotationStrategy</c> 全部无效。
    /// </remarks>
    public interface IProxyConfigSink
    {
        /// <summary>
        /// 应用本轮代理设置.
        /// </summary>
        /// <param name="options">本轮设置.</param>
        /// <returns>实际生效的代理地址数量（关闭代理或沿用设置时按当前池子返回）.</returns>
        int ApplyProxyConfig(RunProxyOptions options);
    }
}
