// <copyright file="ConfigSectionNormalizer.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Configuration;

using CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 把配置对象里"整节为 <c>null</c>"的节点补成默认实例.
/// </summary>
/// <remarks>
/// <para>为什么需要它：配置属性都写成 <c>public ProxyConfig Proxy { get; set; } = new();</c>（有默认值、
/// 非可空），但 <c>System.Text.Json</c> 遇到请求体里显式的 <c>"proxy": null</c> 会**把属性赋成 null**，
/// 默认值不生效。之后任何一处 <c>config.CrawlerConfig.Proxy.Enabled</c> 都是 NRE——实测
/// <c>POST /api/config</c> 传 <c>"proxy": null</c> 得到 <c>500</c>，message 是
/// <c>Object reference not set to an instance of an object.</c>，而不是一条"哪里写错了"的 400。</para>
/// <para>口径与 15.37（<c>ConfigurationBinder</c> 空值）、15.38（<c>JsonNullTolerance</c>）一致：
/// **显式 null 的含义是"未配置，用默认值"**。所以这里不是报错，而是把默认实例放回去；调用方拿到的对象
/// 一定是完整的，下游消费方（代理轮换、存储工厂、定时清理）不会因为一个 null 而崩。</para>
/// <para>只补"整节为 null"，不动任何已有的值；对已经完整的配置调用是空操作（返回空列表），
/// 且**不会替换已有实例**（引用保持不变），可以安全地在校验前反复调用。</para>
/// </remarks>
public static class ConfigSectionNormalizer
{
    /// <summary>
    /// 就地把 <paramref name="config"/> 里为 <c>null</c> 的配置节补成默认实例.
    /// </summary>
    /// <param name="config">要补齐的配置对象；为 <c>null</c> 时直接返回空列表（调用方自己决定怎么报错）.</param>
    /// <returns>被补上的节点路径（形如 <c>crawlerConfig.proxy</c>）；没有 null 节时返回空列表.</returns>
    public static IReadOnlyList<string> FillMissingSections(AppCrawlerConfig? config)
    {
        if (config == null)
        {
            return [];
        }

        var filled = new List<string>();

        if (config.CrawlerConfig == null)
        {
            config.CrawlerConfig = new CrawlerConfigSection();
            filled.Add("crawlerConfig");
        }

        var crawler = config.CrawlerConfig;

        if (crawler.Basic == null)
        {
            crawler.Basic = new BasicConfig();
            filled.Add("crawlerConfig.basic");
        }

        if (crawler.Domains == null)
        {
            crawler.Domains = new DomainsConfig();
            filled.Add("crawlerConfig.domains");
        }

        if (crawler.Performance == null)
        {
            crawler.Performance = new PerformanceConfig();
            filled.Add("crawlerConfig.performance");
        }

        if (crawler.AntiBot == null)
        {
            crawler.AntiBot = new AntiBotConfig();
            filled.Add("crawlerConfig.antiBot");
        }
        else
        {
            if (crawler.AntiBot.RetryPolicy == null)
            {
                crawler.AntiBot.RetryPolicy = new RetryPolicyConfig();
                filled.Add("crawlerConfig.antiBot.retryPolicy");
            }

            if (crawler.AntiBot.BlockBackoff == null)
            {
                crawler.AntiBot.BlockBackoff = new BlockBackoffConfig();
                filled.Add("crawlerConfig.antiBot.blockBackoff");
            }
        }

        if (crawler.Proxy == null)
        {
            crawler.Proxy = new ProxyConfig();
            filled.Add("crawlerConfig.proxy");
        }

        if (crawler.Storage == null)
        {
            crawler.Storage = new StorageConfig();
            filled.Add("crawlerConfig.storage");
        }
        else
        {
            if (crawler.Storage.BlobGc == null)
            {
                crawler.Storage.BlobGc = new BlobGcConfig();
                filled.Add("crawlerConfig.storage.blobGc");
            }

            if (crawler.Storage.ApiIndexRetention == null)
            {
                crawler.Storage.ApiIndexRetention = new ApiIndexRetentionConfig();
                filled.Add("crawlerConfig.storage.apiIndexRetention");
            }

            if (crawler.Storage.RawDataCleanup == null)
            {
                crawler.Storage.RawDataCleanup = new RawDataCleanupConfig();
                filled.Add("crawlerConfig.storage.rawDataCleanup");
            }
        }

        if (crawler.Monitoring == null)
        {
            crawler.Monitoring = new MonitoringConfig();
            filled.Add("crawlerConfig.monitoring");
        }

        if (crawler.DataProcessing == null)
        {
            crawler.DataProcessing = new DataProcessingConfig();
            filled.Add("crawlerConfig.dataProcessing");
        }

        if (crawler.Seeds == null)
        {
            crawler.Seeds = new SeedsConfig();
            filled.Add("crawlerConfig.seeds");
        }

        if (crawler.Downloads == null)
        {
            crawler.Downloads = new DownloadsConfig();
            filled.Add("crawlerConfig.downloads");
        }

        if (config.Logging == null)
        {
            config.Logging = new LoggingConfig();
            filled.Add("logging");
        }
        else if (config.Logging.LogLevel == null)
        {
            config.Logging.LogLevel = new LogConfigLevel();
            filled.Add("logging.logLevel");
        }

        if (config.ConfigCenter == null)
        {
            config.ConfigCenter = new ConfigCenterConfig();
            filled.Add("configCenter");
        }
        else if (config.ConfigCenter.Consul == null)
        {
            config.ConfigCenter.Consul = new ConsulConfig();
            filled.Add("configCenter.consul");
        }

        return filled;
    }
}
