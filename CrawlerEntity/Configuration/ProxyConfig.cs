// <copyright file="ProxyConfig.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;

    /// <summary>
    /// 代理配置节，用于配置爬虫的代理服务器设置.
    /// </summary>
    public class ProxyConfig
    {
        /// <summary>
        /// Gets or sets a value indicating whether 是否启用代理服务器，启用后爬虫请求会通过代理发送.
        /// </summary>
        public bool Enabled { get; set; } = false;

        /// <summary>
        /// Gets or sets 可用代理服务器的URL列表，格式为"http://ip:port"或"https://ip:port".
        /// </summary>
        public string[] ProxyUrls { get; set; } = [];

        /// <summary>
        /// Gets or sets 加密后的代理服务器URL列表，仅用于配置文件存储.
        /// </summary>
        public string[] EncryptedProxyUrls { get; set; } = [];

        /// <summary>
        /// Gets or sets 代理服务器轮换策略，用于决定如何从代理列表中选择下一个代理服务器.
        /// </summary>
        public ProxyRotationStrategy RotationStrategy { get; set; } = ProxyRotationStrategy.RoundRobin;

        /// <summary>
        /// Gets or sets 代理服务器可用性测试的间隔时间（分钟），定期测试代理是否可用并更新可用代理列表.
        /// </summary>
        public int TestIntervalMinutes { get; set; } = 30;

        /// <summary>
        /// Gets or sets a value indicating whether 代理不可用时允许直连（默认 <c>false</c>：拒绝直连）.
        /// </summary>
        /// <remarks>
        /// 默认关闭是安全取向：代理的意义就是"别用真实出口 IP"。代理全挂时静默直连，
        /// 等于一边以为在隐藏一边把真实 IP 交出去，而且日志里什么都看不出来。
        /// 打开后直连会用 Warning 明确记一条，避免"以为走了代理"。
        /// </remarks>
        public bool AllowDirectFallback { get; set; } = false;

        /// <summary>
        /// Gets or sets 代理可用性探测用的 URL（空 = 不探测）.
        /// </summary>
        /// <remarks>
        /// 刻意不给默认值：默认写 google 在国内环境永远失败，会把好代理判成坏代理。
        /// </remarks>
        public string TestUrl { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 单个代理探测的超时（秒）.
        /// </summary>
        public int TestTimeoutSeconds { get; set; } = 8;
    }
}