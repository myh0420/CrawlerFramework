// <copyright file="CrawlRunConfigurationFactory.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Configuration
{
    using System;
    using System.Linq;
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 把 appsettings 的 <c>crawlerConfig</c> 段翻译成一次运行的 <see cref="AdvancedCrawlConfiguration"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 存在的理由：监控页的 Start 按钮以前根本不读配置 —— 后端 <c>CrawlerHub</c> 里 new 了一份硬编码
    /// <see cref="AdvancedCrawlConfiguration"/>（<c>SeedUrls = ["https://example.com"]</c>、深度 2、并发 5），
    /// 于是「在 Config 页填了种子网址、点保存、点启动」这件事在行为上是空的：抓的是 IANA 保留域名，
    /// 页面上看不出任何错误，只看到任务跑完、列表里一条都没有。
    /// </para>
    /// <para>
    /// 现在两条入口（SignalR 与 <c>POST /api/Monitor/control/start</c>）都走这里，
    /// 配置页里能改的东西才真的对应得上行为。
    /// </para>
    /// </remarks>
    public static class CrawlRunConfigurationFactory
    {
        /// <summary>
        /// 按配置段生成一次运行的配置.
        /// </summary>
        /// <param name="section">appsettings 的 <c>crawlerConfig</c> 段.</param>
        /// <returns>运行配置；种子列表为空时原样返回空，由调用方决定是拒绝还是兜底.</returns>
        public static AdvancedCrawlConfiguration FromAppConfig(CrawlerConfigSection section)
        {
            ArgumentNullException.ThrowIfNull(section);

            var basic = section.Basic ?? new BasicConfig();
            var domains = section.Domains ?? new DomainsConfig();
            var performance = section.Performance ?? new PerformanceConfig();
            var antiBot = section.AntiBot ?? new AntiBotConfig();
            var seeds = section.Seeds ?? new SeedsConfig();
            var downloads = section.Downloads ?? new DownloadsConfig();
            var dataProcessing = section.DataProcessing ?? new DataProcessingConfig();
            var monitoring = section.Monitoring ?? new MonitoringConfig();

            return new AdvancedCrawlConfiguration
            {
                // Basic：范围与节奏
                MaxConcurrentTasks = basic.MaxConcurrentTasks,
                MaxDepth = basic.MaxDepth,
                MaxPages = basic.MaxPages,
                RequestDelay = basic.RequestDelay,
                TimeoutSeconds = basic.TimeoutSeconds,
                RespectRobotsTxt = basic.RespectRobotsTxt,
                RespectCrawlDelay = basic.RespectCrawlDelay,
                FollowRedirects = basic.FollowRedirects,
                PerDomainMaxConcurrency = basic.PerDomainMaxConcurrency,

                // Domains：只让这些站点进队列
                AllowedDomains = domains.AllowedDomains ?? [],
                BlockedPatterns = domains.BlockedPatterns ?? [],

                // Performance
                MemoryLimitMB = performance.MemoryLimitMB,
                MaxQueueSize = performance.MaxQueueSize,
                EnableCompression = performance.EnableCompression,

                // Seeds：这就是"点启动之后抓哪些网址"的唯一来源
                SeedUrls = [.. seeds.SeedUrls ?? []],

                // Downloads
                IncludeRawData = downloads.IncludeRawData,

                // AntiBot：反爬判定与重试节奏
                EnableAntiBotDetection = antiBot.EnableDetection,
                RetryPolicy = new RetryPolicy
                {
                    MaxRetries = antiBot.RetryPolicy?.MaxRetries,
                    InitialDelay = antiBot.RetryPolicy?.InitialDelay,
                    BackoffMultiplier = antiBot.RetryPolicy?.BackoffMultiplier,
                    MaxDelay = antiBot.RetryPolicy?.MaxDelay,
                },

                // 数据清洗：去重与正文长度下限
                DataCleaningSettings = new DataCleaningSettings
                {
                    RemoveDuplicateContent = dataProcessing.RemoveDuplicateContent,
                    MinDuplicateChars = dataProcessing.MinDuplicateChars,
                    DedupScope = dataProcessing.DedupScope,
                    DedupHostRules = (dataProcessing.DedupHostRules ?? [])
                        .Select(rule => new DedupHostRule(rule.Host ?? string.Empty, rule.Enabled, rule.MinDuplicateChars, rule.Scope))
                        .ToArray(),
                    RemoveScriptsAndStyles = dataProcessing.RemoveScriptsAndStyles,
                    NormalizeText = dataProcessing.NormalizeText,
                    MinContentLength = dataProcessing.MinContentLength,
                },

                // 监控
                MonitoringSettings = new MonitoringSettings
                {
                    EnableMetrics = monitoring.EnableMetrics,
                    EnableTracing = monitoring.EnableTracing,
                    MetricsIntervalSeconds = monitoring.MetricsIntervalSeconds,
                },

                // EnableJavascript / ProxySettings / RedirectPolicy 故意不填：
                // 它们属于"配置里另有真身"的段（crawlerConfig:Headless、crawlerConfig:Proxy），
                // 在这里赋一个非空值等于用运行配置盖掉运维在配置文件里的选择。
            };
        }
    }
}
