// <copyright file="RobotsTxtParser.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Robots
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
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
        /// 缓存的robots.txt内容，键为域名（含端口），值为"只加载一次"的惰性任务.
        /// </summary>
        /// <remarks>
        /// 用 <see cref="Lazy{T}"/> + <see cref="ConcurrentDictionary{TKey,TValue}"/> 而不是普通字典：
        /// 多个工作线程同时抓到同域的第一页时，普通字典会各 miss 一次、各下一份 robots.txt（N 个请求），
        /// 并发写同一个 Dictionary 还可能直接抛异常（被 catch 吞成"允许"）。
        /// </remarks>
        private readonly ConcurrentDictionary<string, Lazy<Task<RobotsTxt>>> cache = new(StringComparer.OrdinalIgnoreCase);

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
                var robotsTxt = await this.GetRobotsAsync(url).ConfigureAwait(false);
                return robotsTxt.IsAllowed(url, userAgent);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to check robots.txt for {Url}", url);
                return true; // 出错时默认允许
            }
        }

        /// <summary>
        /// 取已加载的 robots.txt 里声明的 Crawl-delay（同步，不触发下载）.
        /// </summary>
        /// <param name="url">要查询的 URL.</param>
        /// <param name="crawlDelay">站点声明的两次请求最小间隔；未声明为 <c>null</c>.</param>
        /// <param name="userAgent">用户代理. 默认值为 "*".</param>
        /// <returns>该域名的 robots.txt 已经加载成功时为 true；尚未加载或仍在下载中为 false.</returns>
        /// <remarks>
        /// 调用方（引擎）在 <see cref="IsAllowedAsync"/> 之后紧接着问一次，此时缓存里那份
        /// <see cref="Lazy{T}"/> 必然已完成，所以这里是纯字典命中，不会多一次网络请求。
        /// 之所以做成同步：限速必须在"发请求前"确定，再套一层 await 只会把判断点推后。
        /// </remarks>
        public bool TryGetCrawlDelay(string url, out TimeSpan? crawlDelay, string userAgent = "*")
        {
            crawlDelay = null;

            try
            {
                var domain = new Uri(url).GetLeftPart(UriPartial.Authority);

                if (!this.cache.TryGetValue(domain, out var entry) || !entry.IsValueCreated)
                {
                    return false;
                }

                var loadTask = entry.Value;
                if (!loadTask.IsCompletedSuccessfully)
                {
                    return false;
                }

                crawlDelay = loadTask.Result.GetCrawlDelay(userAgent);
                return true;
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Failed to read Crawl-delay for {Url}", url);
                return false;
            }
        }

        /// <summary>
        /// 取该 URL 所属域名的 robots.txt（每个域只真正下载一次）.
        /// </summary>
        /// <param name="url">要查询的 URL.</param>
        /// <returns>解析后的 robots 规则.</returns>
        private Task<RobotsTxt> GetRobotsAsync(string url)
        {
            var uri = new Uri(url);

            // 必须带上端口：只用 Scheme+Host 拼，访问 http://host:8080 时 robots.txt 会被请求到 80 端口，
            // 内网/测试环境（非 80/443）每次都要等满超时，整个域名跟着卡住
            var domain = uri.GetLeftPart(UriPartial.Authority);

            // 同域只加载一次：第二个到达的线程拿到的是同一份 Lazy，不会再发请求
            var entry = this.cache.GetOrAdd(
                domain,
                d => new Lazy<Task<RobotsTxt>>(
                    () => this.LoadRobotsTxtAsync(d),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            return entry.Value;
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
            // 每次初始化都清：这是"新一轮运行"的入口，robots 规则应重新拉（站点会改规则）
            this.ClearCache();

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
        /// <param name="domain">域名（含端口）.</param>
        /// <returns>解析后的 robots 规则；取不到时返回空规则（全部允许）.</returns>
        /// <remarks>
        /// 这里不写缓存：写入由调用方的 <see cref="ConcurrentDictionary{TKey,TValue}.GetOrAdd"/> 负责，
        /// 保证同域只执行一次。失败也返回空规则并被同一份 Lazy 记住——否则每个页面都要重下一次 robots、
        /// 各等一次超时，一个 robots 挂掉的站点会把整站拖成"每页 30 秒"。
        /// </remarks>
        private async Task<RobotsTxt> LoadRobotsTxtAsync(string domain)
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
                    return new RobotsTxt(string.Empty); // 取不到就按"无 robots.txt"处理
                }
            }

            try
            {
                var robotsUrl = $"{domain}/robots.txt";
                var response = await client.GetAsync(robotsUrl).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    this.logger.LogDebug("Loaded robots.txt for {Domain}", domain);
                    return new RobotsTxt(content);
                }

                this.logger.LogDebug("No robots.txt found for {Domain}", domain);
                return new RobotsTxt(string.Empty);
            }
            catch (Exception ex)
            {
                // 一次失败只付一次代价：这份空规则会被本轮缓存住，不会再按页重试
                this.logger.LogWarning(ex, "Failed to load robots.txt for {Domain}（本轮按无规则处理，不再重试）", domain);
                return new RobotsTxt(string.Empty);
            }
            finally
            {
                rented?.Dispose();
            }
        }
    }
}