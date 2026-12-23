// <copyright file="RobotsTxtParser.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Robots
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

    /// <summary>
    /// Robots.txt解析器，用于检查URL是否被网站robots.txt规则允许访问.
    /// </summary>
    public class RobotsTxtParser : ICrawlerComponent
    {
        /// <summary>
        /// 日志记录器实例.
        /// </summary>
        private readonly ILogger logger;

        /// <summary>
        /// HTTP客户端实例，用于下载robots.txt文件.
        /// </summary>
        private readonly HttpClient httpClient;

        /// <summary>
        /// 缓存的robots.txt内容，键为域名，值为解析后的RobotsTxt对象.
        /// </summary>
        private readonly Dictionary<string, RobotsTxt> cache = [];

        /// <summary>
        /// 表示是否内部创建了 HTTP 客户端.
        /// </summary>
        private readonly bool httpClientCreatedInternally;

        /// <summary>
        /// 按需取一个 HttpClient 的工厂（用于让 robots.txt 也走代理）.
        /// </summary>
        /// <remarks>
        /// 这里刻意收一个 <c>Func&lt;HttpClient&gt;</c> 而不是 ProxyManager：CrawlerCore 不引用下载层，
        /// 依赖方向不能为了一个 robots 请求倒过来。代理的挑选、拒绝直连的判定都在注册方做。
        /// </remarks>
        private readonly Func<HttpClient>? clientFactory;

        /// <summary>
        /// 表示是否已初始化.
        /// </summary>
        private bool isInitialized = false;

        /// <summary>
        /// Initializes a new instance of the <see cref="RobotsTxtParser"/> class.
        /// 初始化 <see cref="RobotsTxtParser"/> 类的新实例.
        /// </summary>
        /// <param name="logger">日志记录器实例.</param>
        /// <param name="httpClient">HTTP客户端实例，用于下载robots.txt文件.</param>
        /// <param name="clientFactory">按需创建 HttpClient 的工厂（传了就优先用，用于走代理）.</param>
        public RobotsTxtParser(
            ILogger<RobotsTxtParser>? logger = null,
            HttpClient? httpClient = null,
            Func<HttpClient>? clientFactory = null)
        {
            this.logger = logger ?? NullLogger<RobotsTxtParser>.Instance;
            this.httpClient = httpClient ?? new HttpClient();
            this.httpClientCreatedInternally = httpClient == null;
            this.clientFactory = clientFactory;
        }

        /// <summary>
        /// 检查 URL 是否被允许.
        /// </summary>
        /// <param name="url">要检查的 URL.</param>
        /// <param name="userAgent">用户代理. 默认值为 "*".</param>
        /// <returns>如果 URL 被允许，则为 true；否则为 false.</returns>
        public async Task<bool> IsAllowedAsync(string url, string userAgent = "*")
        {
            try
            {
                var uri = new Uri(url);

                // 必须带上端口：只用 Scheme+Host 拼，访问 http://host:8080 时 robots.txt 会被请求到 80 端口，
                // 内网/测试环境（非 80/443）每次都要等满超时，整个域名跟着卡住
                var domain = uri.GetLeftPart(UriPartial.Authority);

                if (!this.cache.ContainsKey(domain))
                {
                    await this.LoadRobotsTxtAsync(domain);
                }

                if (this.cache.TryGetValue(domain, out var robotsTxt))
                {
                    return robotsTxt.IsAllowed(url, userAgent);
                }

                return true; // 如果没有 robots.txt，默认允许
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to check robots.txt for {Url}", url);
                return true; // 出错时默认允许
            }
        }

        /// <summary>
        /// 清除缓存.
        /// </summary>
        public void ClearCache()
        {
            this.cache.Clear();
        }

        /// <inheritdoc/>
        /// <summary>
        /// 初始化组件.
        /// </summary>
        public Task InitializeAsync()
        {
            if (!this.isInitialized)
            {
                this.isInitialized = true;
                this.logger.LogDebug("RobotsTxtParser initialized successfully");
            }

            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        /// <summary>
        /// 关闭组件.
        /// </summary>
        public Task ShutdownAsync()
        {
            if (this.isInitialized)
            {
                this.isInitialized = false;
                this.ClearCache();

                if (this.httpClientCreatedInternally)
                {
                    this.httpClient.Dispose();
                    this.logger.LogDebug("Disposed internal HttpClient");
                }

                this.logger.LogDebug("RobotsTxtParser shutdown successfully");
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 异步加载 robots.txt 内容.
        /// </summary>
        /// <param name="domain">域名.</param>
        private async Task LoadRobotsTxtAsync(string domain)
        {
            HttpClient client = this.httpClient;
            HttpClient? rented = null;

            // robots.txt 也是真实请求：走代理时不能从另一个"裸"客户端发出去，
            // 否则代理只在页面请求上生效，域名和真实出口 IP 还是漏了。
            if (this.clientFactory != null)
            {
                try
                {
                    rented = this.clientFactory();
                    client = rented;
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Skip robots.txt for {Domain}: no usable proxy client", domain);
                    this.cache[domain] = new RobotsTxt(string.Empty); // 取不到就按"无 robots.txt"处理
                    return;
                }
            }

            try
            {
                var robotsUrl = $"{domain}/robots.txt";
                var response = await client.GetAsync(robotsUrl);

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    this.cache[domain] = new RobotsTxt(content);
                    this.logger.LogDebug("Loaded robots.txt for {Domain}", domain);
                }
                else
                {
                    this.cache[domain] = new RobotsTxt(string.Empty); // 空的 robots.txt
                    this.logger.LogDebug("No robots.txt found for {Domain}", domain);
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to load robots.txt for {Domain}", domain);
                this.cache[domain] = new RobotsTxt(string.Empty); // 出错时创建空的
            }
            finally
            {
                rented?.Dispose();
            }
        }
    }
}