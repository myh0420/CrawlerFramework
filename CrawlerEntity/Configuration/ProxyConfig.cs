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
        /// Gets or sets 可用代理服务器的URL列表.
        /// </summary>
        /// <remarks>
        /// 支持 <c>http://ip:port</c>、<c>https://ip:port</c>、<c>socks5://ip:port</c>、
        /// <c>socks4://</c> / <c>socks4a://</c>，也接受不带协议的 <c>host:port</c> 与
        /// 带凭据的 <c>host:port:user:pass</c>、<c>socks5://user:pass@host:port</c>。
        /// 解析口径统一在 <see cref="ProxyAddress"/>，校验器与代理池共用同一份实现。
        /// </remarks>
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

        /// <summary>
        /// Gets or sets 复活所需的连续探测成功轮数（迟滞；默认 2，范围 1~5）.
        /// </summary>
        /// <remarks>
        /// 探测成功一次就回池，会让"时好时坏"的代理按巡检间隔稳定上下线：每轮都复活、几个请求后又被打回禁用。
        /// 要求连续 N 轮成功，等价于要求它至少稳定一个完整的巡检周期以上；
        /// 同一个代理复活过几次后再想回池，门槛会按次数递增（见 <c>ProxyManager.ReviveRequirement</c>）。
        /// </remarks>
        public int ReviveAfterSuccesses { get; set; } = 2;

        /// <summary>
        /// 默认的供应商 API Key 环境变量名.
        /// </summary>
        public const string DefaultSupplierApiKeyVariable = "CRAWLER_PROXY_SUPPLIER_KEY";

        /// <summary>
        /// Gets or sets 代理供应商的拉取地址（空 = 不用供应商，仍用 <see cref="ProxyUrls"/>）.
        /// </summary>
        /// <remarks>
        /// <para>
        /// 这里只放地址，不放密钥：供应商列表接口几乎都带鉴权，把 Key 写进配置文件意味着
        /// 它会随 <c>GET /api/config</c>、日志、备份一起流出去。密钥统一从环境变量读，
        /// 变量名由 <see cref="SupplierApiKeyVariable"/> 指定。
        /// </para>
        /// <para>
        /// 注意这是一个**外部 URL 注入点**：填成内网地址就等于让进程去访问内网
        /// （SSRF 面）。只允许 http/https，且只能由本机运维通过配置文件/接口写入，
        /// 不接受任何爬取内容里的值。
        /// </para>
        /// </remarks>
        public string SupplierUrl { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 存放供应商 API Key 的环境变量名（默认 <c>CRAWLER_PROXY_SUPPLIER_KEY</c>）.
        /// </summary>
        public string SupplierApiKeyVariable { get; set; } = DefaultSupplierApiKeyVariable;

        /// <summary>
        /// Gets or sets 供应商列表的刷新间隔（分钟）；0 = 关闭（默认）.
        /// </summary>
        /// <remarks>
        /// 供应商列表本身有有效期，靠"定期重拉 + 与上一批做差集"续期：
        /// 新出现的补进池子、消失的从池子移除，仍在列表里的实例保留成败计数与延迟样本。
        /// </remarks>
        public int SupplierRefreshMinutes { get; set; } = 0;

        /// <summary>
        /// Gets or sets 拉取供应商列表的超时（秒，1~120）.
        /// </summary>
        public int SupplierTimeoutSeconds { get; set; } = 15;

        /// <summary>
        /// Gets or sets 允许拉取的供应商主机白名单（空 = 不限制，仅校验协议）.
        /// </summary>
        /// <remarks>
        /// <para>
        /// 每一项是主机名，可写 <c>*.example.com</c> 表示"example.com 的任意子域"（不含 example.com 本身）。
        /// 不含协议、端口、路径——写错这些一律校验失败，避免"看着像白名单、实际匹配不上"。
        /// </para>
        /// <para>
        /// 空列表是兼容默认值，但**不是安全默认值**：<see cref="SupplierUrl"/> 是外部 URL 注入点，
        /// 只校验 http/https 挡不住"指到内网"（以及 302 跳到内网）。生产环境应当配成供应商的真实域名，
        /// 这样即便配置被改成内网地址、或供应商把重定向指向别处，请求也发不出去。
        /// </para>
        /// </remarks>
        public List<string> SupplierAllowedHosts { get; set; } = [];
    }
}