// <copyright file="RunConfigAudit.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models
{
    using System;
    using System.Linq;

    /// <summary>
    /// <c>POST /api/Monitor/control/start</c> 请求体里哪些字段真正参与本轮运行.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 这个类存在的理由：请求体是 <see cref="Configuration.AdvancedCrawlConfiguration"/>，
    /// 它有 30 多个字段，但引擎只认识其中一部分 —— 剩下的悄悄从 appsettings 读。
    /// 于是"我在请求里把每域名并发设成 1"这种操作完全不生效，而且没有任何提示：
    /// 实测配 1 仍跑出 8 个并发（见评估文档 15.71）。
    /// </para>
    /// <para>
    /// 现在改为显式分档：能生效的写进 <see cref="Applied"/>，只能从 appsettings 读的写进
    /// <see cref="Ignored"/>，并把这份清单随 <c>control/start</c> 的响应返回。
    /// 单测用反射遍历请求体的所有公共属性，断言每个属性都出现在这两张表里 ——
    /// 以后加了字段却忘了接线，测试会直接红。
    /// </para>
    /// </remarks>
    public static class RunConfigAudit
    {
        /// <summary>
        /// 参与本轮运行、改请求体就生效的字段.
        /// </summary>
        public static readonly string[] Applied =
        [
            nameof(Configuration.CrawlConfiguration.MaxConcurrentTasks),
            nameof(Configuration.CrawlConfiguration.MaxDepth),
            nameof(Configuration.CrawlConfiguration.MaxPages),
            nameof(Configuration.CrawlConfiguration.RequestDelay),
            nameof(Configuration.CrawlConfiguration.RespectRobotsTxt),
            nameof(Configuration.CrawlConfiguration.RespectCrawlDelay),
            nameof(Configuration.CrawlConfiguration.ConditionalRequests),
            nameof(Configuration.CrawlConfiguration.AllowedDomains),
            nameof(Configuration.CrawlConfiguration.BlockedPatterns),
            nameof(Configuration.AdvancedCrawlConfiguration.PerDomainMaxConcurrency),
            nameof(Configuration.AdvancedCrawlConfiguration.DataCleaningSettings),
            nameof(Configuration.AdvancedCrawlConfiguration.PluginsDirectory),
            nameof(Configuration.CrawlConfiguration.TimeoutSeconds),
            nameof(Configuration.CrawlConfiguration.SeedUrls),
            nameof(Configuration.CrawlConfiguration.FollowRedirects),
            nameof(Configuration.AdvancedCrawlConfiguration.ProxySettings),
            nameof(Configuration.AdvancedCrawlConfiguration.EnableJavascript),
            nameof(Configuration.AdvancedCrawlConfiguration.JavascriptWaitForSelectors),
            nameof(Configuration.AdvancedCrawlConfiguration.JavascriptTimeoutSeconds),
            nameof(Configuration.AdvancedCrawlConfiguration.IncludeRawData),
            nameof(Configuration.AdvancedCrawlConfiguration.EnableCompression),
            nameof(Configuration.AdvancedCrawlConfiguration.RetryPolicy),
            nameof(Configuration.AdvancedCrawlConfiguration.RedirectPolicy),
            nameof(Configuration.AdvancedCrawlConfiguration.EnableAntiBotDetection),
        ];

        /// <summary>
        /// 只从 appsettings / 依赖注入读取、改请求体无效的字段.
        /// </summary>
        public static readonly string[] Ignored =
        [
            nameof(Configuration.CrawlConfiguration.StorageType),
            nameof(Configuration.CrawlConfiguration.ConnectionString),
            nameof(Configuration.CrawlConfiguration.OutputDirectory),
            nameof(Configuration.AdvancedCrawlConfiguration.MemoryLimitMB),
            nameof(Configuration.AdvancedCrawlConfiguration.MaxQueueSize),
            nameof(Configuration.AdvancedCrawlConfiguration.CacheSettings),
            nameof(Configuration.AdvancedCrawlConfiguration.MonitoringSettings),
        ];

        /// <summary>
        /// 一项字段里只有部分子字段生效的情况.
        /// </summary>
        /// <remarks>
        /// 用"属性名.子字段"这种点号写法并不指向真实属性，所以不能混进 <see cref="Ignored"/>（那张表会被反射校验）。
        /// 存在的理由：<c>proxySettings</c> 的 <c>enabled</c> / <c>proxyUrls</c> / <c>rotationStrategy</c>
        /// 现在都认请求体，只有 <c>proxyTestIntervalMinutes</c> 不认 —— 决定它的是后台巡检任务，
        /// 每轮从 appsettings 读（改 appsettings 后最迟 30 秒按新周期排程，无需重启）。
        /// 整项记进 Applied 会让人以为它也跟着生效，那正是这轮要消灭的"静默忽略"。
        /// </remarks>
        public static readonly string[] PartiallyApplied =
        [
            "ProxySettings.ProxyTestIntervalMinutes",
            "RedirectPolicy.AllowedRedirectHosts",
        ];

        /// <summary>
        /// 给响应和日志用的一句话说明.
        /// </summary>
        public const string Note =
            "ignored 里的字段只从 appsettings.json 读取，改请求体不生效；" +
            "applied 里的 RequestDelay 只收紧不放松：运行期只能把每域名间隔调大，调小（含关闭限速）请改 appsettings.json；" +
            "partiallyApplied 里的子字段仍只认 appsettings（如 proxyTestIntervalMinutes 由后台巡检读取，改 appsettings 后最迟 30 秒按新周期排程，不必重启）；" +
            "retryPolicy 的 maxRetries / initialDelay / backoffMultiplier / maxDelay / retryableStatusCodes 都认请求体" +
            "（retryableStatusCodes 为空表示没表态、沿用黑名单判据；写了就按白名单判，白名单之外的 4xx 不再重试）；" +
            "redirectPolicy 的 crossHostRedirects / maxRedirects 都认请求体，allowedRedirectHosts 只在 crossHostRedirects=allow-list 时参与判定；" +
            "enableAntiBotDetection 认请求体，但需要容器里注册了 AntiBotDetectionService，否则检测仍被跳过（启动时会打警告）";

        /// <summary>
        /// 判断某个字段名是否被这两张表覆盖（大小写不敏感）.
        /// </summary>
        /// <param name="propertyName">字段名.</param>
        /// <returns>覆盖返回 true.</returns>
        public static bool IsCovered(string propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return false;
            }

            return Applied.Contains(propertyName, StringComparer.OrdinalIgnoreCase)
                || Ignored.Contains(propertyName, StringComparer.OrdinalIgnoreCase);
        }
    }
}
