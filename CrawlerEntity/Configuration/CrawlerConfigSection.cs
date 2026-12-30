// <copyright file="CrawlerConfigSection.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerEntity.Configuration
{
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json.Serialization;
    using CrawlerEntity.Configuration;

    /// <summary>
    /// 爬虫配置主节.
    /// </summary>
    public class CrawlerConfigSection
    {
        /// <summary>
        /// Gets or sets 基础配置节.
        /// </summary>
        [JsonPropertyName("Basic")]
        public BasicConfig Basic { get; set; } = new BasicConfig();

        /// <summary>
        /// Gets or sets 域名配置节.
        /// </summary>
        [JsonPropertyName("Domains")]
        public DomainsConfig Domains { get; set; } = new DomainsConfig();

        /// <summary>
        /// Gets or sets 性能配置节.
        /// </summary>
        [JsonPropertyName("Performance")]
        public PerformanceConfig Performance { get; set; } = new PerformanceConfig();

        /// <summary>
        /// Gets or sets 反爬虫配置节.
        /// </summary>
        [JsonPropertyName("AntiBot")]
        public AntiBotConfig AntiBot { get; set; } = new AntiBotConfig();

        /// <summary>
        /// Gets or sets 代理配置节.
        /// </summary>
        [JsonPropertyName("Proxy")]
        public ProxyConfig Proxy { get; set; } = new ProxyConfig();

        /// <summary>
        /// Gets or sets 存储配置节.
        /// </summary>
        [JsonPropertyName("Storage")]
        public StorageConfig Storage { get; set; } = new StorageConfig();

        /// <summary>
        /// Gets or sets 监控配置节.
        /// </summary>
        [JsonPropertyName("Monitoring")]
        public MonitoringConfig Monitoring { get; set; } = new MonitoringConfig();

        /// <summary>
        /// Gets or sets 数据处理配置节.
        /// </summary>
        [JsonPropertyName("DataProcessing")]
        public DataProcessingConfig DataProcessing { get; set; } = new DataProcessingConfig();

        /// <summary>
        /// Gets or sets 种子配置节.
        /// </summary>
        [JsonPropertyName("Seeds")]
        public SeedsConfig Seeds { get; set; } = new SeedsConfig();

        /// <summary>
        /// Gets or sets 下载层体积与原始字节策略.
        /// </summary>
        [JsonPropertyName("Downloads")]
        public DownloadsConfig Downloads { get; set; } = new DownloadsConfig();

        /// <summary>
        /// Gets or sets 解析配置节（字段抽取规则）.
        /// </summary>
        /// <remarks>
        /// 运行时读这一节走的是 IConfiguration（见 <c>ReadSelectorExtraction</c>），这里建模是给
        /// <c>/api/config</c> 与配置页用的：两边的字段名必须一致，否则页面上改了、抓取时不生效。
        /// </remarks>
        [JsonPropertyName("Parsing")]
        public ParsingConfig Parsing { get; set; } = new ParsingConfig();

        /// <summary>
        /// 将当前爬虫配置转换为 AdvancedCrawlConfiguration 实例.
        /// </summary>
        /// <returns>转换后的 AdvancedCrawlConfiguration 实例.</returns>
        public AdvancedCrawlConfiguration ToAdvancedCrawlConfiguration()
        {
            return new AdvancedCrawlConfiguration
            {
                // 基础配置
                MaxConcurrentTasks = this.Basic.MaxConcurrentTasks,
                MaxDepth = this.Basic.MaxDepth,
                MaxPages = this.Basic.MaxPages,
                PerDomainMaxConcurrency = this.Basic.PerDomainMaxConcurrency,
                RequestDelay = this.Basic.RequestDelay,
                TimeoutSeconds = this.Basic.TimeoutSeconds,
                RespectRobotsTxt = this.Basic.RespectRobotsTxt,
                RespectCrawlDelay = this.Basic.RespectCrawlDelay,
                FollowRedirects = this.Basic.FollowRedirects,
                AllowedDomains = this.Domains.AllowedDomains,
                BlockedPatterns = this.Domains.BlockedPatterns,

                // 性能配置
                MemoryLimitMB = this.Performance.MemoryLimitMB,
                MaxQueueSize = this.Performance.MaxQueueSize,
                EnableCompression = this.Performance.EnableCompression,

                // 反爬虫配置
                EnableAntiBotDetection = this.AntiBot.EnableDetection,
                RetryPolicy = new RetryPolicy
                {
                    MaxRetries = this.AntiBot.RetryPolicy.MaxRetries,
                    InitialDelay = this.AntiBot.RetryPolicy.InitialDelay,
                    BackoffMultiplier = this.AntiBot.RetryPolicy.BackoffMultiplier,
                    MaxDelay = this.AntiBot.RetryPolicy.MaxDelay,
                },

                // 代理配置
                ProxySettings = new ProxySettings
                {
                    Enabled = this.Proxy.Enabled,
                    ProxyUrls = this.Proxy.ProxyUrls,
                    RotationStrategy = this.Proxy.RotationStrategy,
                    ProxyTestIntervalMinutes = this.Proxy.TestIntervalMinutes,
                },

                // 监控配置
                MonitoringSettings = new MonitoringSettings
                {
                    EnableMetrics = this.Monitoring.EnableMetrics,
                    EnableTracing = this.Monitoring.EnableTracing,
                    MetricsIntervalSeconds = this.Monitoring.MetricsIntervalSeconds,
                },

                // 数据处理配置
                DataCleaningSettings = new DataCleaningSettings
                {
                    RemoveDuplicateContent = this.DataProcessing.RemoveDuplicateContent,
                    MinDuplicateChars = this.DataProcessing.MinDuplicateChars,
                    DedupScope = this.DataProcessing.DedupScope,
                    DedupHostRules = (this.DataProcessing.DedupHostRules ?? new List<DedupHostRuleConfig>())
                        .Where(rule => !string.IsNullOrWhiteSpace(rule.Host))
                        .Select(rule => new DedupHostRule(rule.Host.Trim(), rule.Enabled, rule.MinDuplicateChars, rule.Scope))
                        .ToList(),
                    RemoveScriptsAndStyles = this.DataProcessing.RemoveScriptsAndStyles,
                    NormalizeText = this.DataProcessing.NormalizeText,
                    MinContentLength = this.DataProcessing.MinContentLength,
                },

                // 是否包含原始数据（跟 DownloadsConfig 默认值保持 false）
                IncludeRawData = false,
            };
        }
    }
}
