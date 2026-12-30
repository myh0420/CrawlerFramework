// <copyright file="ConfigValidator.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;

    /// <summary>
    /// 配置验证服务实现.
    /// </summary>
    public class ConfigValidator : IConfigValidator
    {
        /// <summary>
        /// 验证应用爬虫配置的有效性，包括基础配置、域名配置、代理配置、种子URL、性能配置、反爬虫配置、存储配置、监控配置、数据处理配置和日志配置的验证.
        /// </summary>
        /// <param name="config">要验证的应用爬虫配置实例.</param>
        /// <returns>验证结果，包含验证是否通过、错误信息和警告信息.</returns>
        public ValidationResult Validate(AppCrawlerConfig config)
        {
            var result = new ValidationResult();

            if (config == null)
            {
                result.Errors.Add("Configuration cannot be null");
                return result;
            }

            // 显式 null 的含义是"未配置，用默认值"（口径同 15.37 / 15.38 / 15.39）。
            // 修前这里是裸解引用：POST /api/config 传 "proxy": null 直接 NRE → 500，
            // 报的是 "Object reference not set..."，而不是一条能看懂的错误。
            var filled = ConfigSectionNormalizer.FillMissingSections(config);
            if (filled.Count > 0)
            {
                result.Warnings.Add(
                    $"以下配置节为 null，已按默认值处理：{string.Join(", ", filled)}");
            }

            var crawlerConfig = config.CrawlerConfig;

            // 基础配置验证
            if (crawlerConfig.Basic.MaxConcurrentTasks <= 0)
            {
                result.Errors.Add("MaxConcurrentTasks must be greater than 0");
            }

            if (crawlerConfig.Basic.MaxConcurrentTasks > 100)
            {
                result.Warnings.Add("High concurrency may cause performance issues");
            }

            if (crawlerConfig.Basic.MaxDepth < 0)
            {
                result.Errors.Add("MaxDepth cannot be negative");
            }

            if (crawlerConfig.Basic.MaxDepth > 10)
            {
                result.Warnings.Add("Very deep crawling may take long time");
            }

            if (crawlerConfig.Basic.MaxPages <= 0)
            {
                result.Errors.Add("MaxPages must be greater than 0");
            }

            if (crawlerConfig.Basic.RequestDelay.TotalMilliseconds < 0)
            {
                result.Errors.Add("RequestDelay cannot be negative");
            }

            if (crawlerConfig.Basic.TimeoutSeconds <= 0)
            {
                result.Errors.Add("TimeoutSeconds must be greater than 0");
            }

            // 域名配置验证
            if (crawlerConfig.Domains.AllowedDomains != null)
            {
                foreach (var domain in crawlerConfig.Domains.AllowedDomains)
                {
                    if (string.IsNullOrWhiteSpace(domain))
                    {
                        result.Errors.Add("AllowedDomains contains empty domain");
                    }

                    if (!Uri.TryCreate($"http://{domain}", UriKind.Absolute, out _))
                    {
                        result.Warnings.Add($"Domain '{domain}' may not be valid");
                    }
                }
            }

            if (crawlerConfig.Domains.BlockedPatterns != null)
            {
                foreach (var pattern in crawlerConfig.Domains.BlockedPatterns)
                {
                    if (string.IsNullOrWhiteSpace(pattern))
                    {
                        result.Errors.Add("BlockedPatterns contains empty pattern");
                    }
                }
            }

            // 代理配置验证
            // 用 ProxyAddress 的同一套解析口径：以前只数冒号段数，"ftp://host:21" 能过校验、
            // 进池子却被丢弃，"host:port:user:pass" 能过校验、凭据却被静默丢掉
            if (crawlerConfig.Proxy.Enabled && crawlerConfig.Proxy.ProxyUrls != null)
            {
                foreach (var proxy in crawlerConfig.Proxy.ProxyUrls)
                {
                    if (string.IsNullOrWhiteSpace(proxy))
                    {
                        result.Errors.Add("ProxyUrls contains empty proxy");
                        continue;
                    }

                    if (!ProxyAddress.TryParse(proxy, out _, out var proxyError))
                    {
                        result.Errors.Add($"Invalid proxy address '{proxy}': {proxyError}");
                    }
                }
            }

            // 巡检间隔允许 0：0 是"关掉巡检"的合法写法（README 7.7 与实际行为一致），
            // 旧规则要求 >0，导致手改文件能关、POST /api/config 关不掉——同一条规则两套口径
            if (crawlerConfig.Proxy.TestIntervalMinutes < 0)
            {
                result.Errors.Add("TestIntervalMinutes must be 0 (disabled) or greater");
            }

            if (crawlerConfig.Proxy.ReviveAfterSuccesses is < 1 or > 5)
            {
                result.Errors.Add("ReviveAfterSuccesses must be between 1 and 5");
            }

            if (crawlerConfig.Proxy.SupplierRefreshMinutes < 0)
            {
                result.Errors.Add("SupplierRefreshMinutes must be 0 (disabled) or greater");
            }

            if (crawlerConfig.Proxy.SupplierTimeoutSeconds is < 1 or > 120)
            {
                result.Errors.Add("SupplierTimeoutSeconds must be between 1 and 120");
            }

            // 外部 URL 注入点：只允许 http/https。这里拦一次的目的不是防 SSRF（那要靠部署边界），
            // 而是别让 file:// / 内网别名一类的写法悄悄生效
            if (!string.IsNullOrWhiteSpace(crawlerConfig.Proxy.SupplierUrl))
            {
                if (!Uri.TryCreate(crawlerConfig.Proxy.SupplierUrl, UriKind.Absolute, out var supplierUri) ||
                    (supplierUri.Scheme != Uri.UriSchemeHttp && supplierUri.Scheme != Uri.UriSchemeHttps))
                {
                    result.Errors.Add("SupplierUrl must be an absolute http/https URL");
                }
            }

            // 白名单只接受 host 或 host:port（可带 *. 前缀）：写进协议/路径会让它"看着像白名单、实际一条都匹配不上"，
            // 这种配置比不配更危险（人以为挡住了）
            foreach (var host in crawlerConfig.Proxy.SupplierAllowedHosts ?? [])
            {
                if (!SupplierHostAllowList.TryNormalize(host, out _))
                {
                    result.Errors.Add(
                        $"SupplierAllowedHosts entry '{host}' must be 'host' or 'host:port' (optional '*.' prefix) without scheme or path");
                }
            }

            // 种子URL验证
            if (crawlerConfig.Seeds.SeedUrls != null)
            {
                foreach (var url in crawlerConfig.Seeds.SeedUrls)
                {
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        result.Errors.Add("SeedUrls contains empty URL");
                        continue;
                    }

                    if (!Uri.TryCreate(url, UriKind.Absolute, out _))
                    {
                        result.Errors.Add($"Invalid seed URL: {url}");
                    }
                }
            }

            // 性能配置验证
            if (crawlerConfig.Performance.MemoryLimitMB <= 0)
            {
                result.Errors.Add("MemoryLimitMB must be greater than 0");
            }

            if (crawlerConfig.Performance.MemoryLimitMB > 2048)
            {
                result.Warnings.Add("Very high memory limit may cause system issues");
            }

            if (crawlerConfig.Performance.MaxQueueSize <= 0)
            {
                result.Errors.Add("MaxQueueSize must be greater than 0");
            }

            // 反爬虫配置验证
            if (crawlerConfig.AntiBot.RetryPolicy.MaxRetries < 0)
            {
                result.Errors.Add("AntiBot.RetryPolicy.MaxRetries cannot be negative");
            }

            if (crawlerConfig.AntiBot.RetryPolicy.InitialDelay.TotalMilliseconds < 0)
            {
                result.Errors.Add("AntiBot.RetryPolicy.InitialDelay cannot be negative");
            }

            if (crawlerConfig.AntiBot.RetryPolicy.BackoffMultiplier < 1.0)
            {
                result.Errors.Add("AntiBot.RetryPolicy.BackoffMultiplier must be at least 1.0");
            }

            if (crawlerConfig.AntiBot.RetryPolicy.MaxDelay.TotalMilliseconds < crawlerConfig.AntiBot.RetryPolicy.InitialDelay.TotalMilliseconds)
            {
                result.Errors.Add("AntiBot.RetryPolicy.MaxDelay cannot be less than InitialDelay");
            }

            // 存储配置验证
            if (string.IsNullOrWhiteSpace(crawlerConfig.Storage.Type))
            {
                result.Errors.Add("Storage.Type cannot be empty");
            }

            if (crawlerConfig.Storage.Type.Equals("FileSystem", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(crawlerConfig.Storage.FileSystemPath))
                {
                    result.Errors.Add("Storage.FileSystemPath cannot be empty when Type is FileSystem");
                }
            }
            else if (crawlerConfig.Storage.Type.Equals("Database", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(crawlerConfig.Storage.DatabaseConnection))
                {
                    result.Errors.Add("Storage.DatabaseConnection cannot be empty when Type is Database");
                }
            }
            else if (!crawlerConfig.Storage.Type.Equals("None", StringComparison.OrdinalIgnoreCase))
            {
                result.Warnings.Add($"Unknown storage type: {crawlerConfig.Storage.Type}");
            }

            // 监控配置验证
            if (crawlerConfig.Monitoring.MetricsIntervalSeconds <= 0)
            {
                result.Errors.Add("Monitoring.MetricsIntervalSeconds must be greater than 0");
            }

            // 数据处理配置验证
            if (crawlerConfig.DataProcessing.MinContentLength < 0)
            {
                result.Errors.Add("DataProcessing.MinContentLength cannot be negative");
            }

            // Logging配置验证
            if (config.Logging?.LogLevel == null)
            {
                result.Errors.Add("Logging.LogLevel configuration is missing");
            }
            else
            {
                // 验证日志级别是否有效
                var validLogLevels = new[] { "Trace", "Debug", "Information", "Warning", "Error", "Critical", "None" };
                ValidateLogLevel(config.Logging.LogLevel.Default, "Logging.LogLevel.Default", validLogLevels, result);
                ValidateLogLevel(config.Logging.LogLevel.Microsoft, "Logging.LogLevel.Microsoft", validLogLevels, result);
                ValidateLogLevel(config.Logging.LogLevel.System, "Logging.LogLevel.System", validLogLevels, result);
                ValidateLogLevel(config.Logging.LogLevel.MicrosoftAspNetCore, "Logging.LogLevel.Microsoft.AspNetCore", validLogLevels, result);
            }

            // 配置中心验证
            if (config.ConfigCenter != null && config.ConfigCenter.Enabled)
            {
                if (string.IsNullOrWhiteSpace(config.ConfigCenter.Type))
                {
                    result.Errors.Add("ConfigCenter.Type cannot be empty when ConfigCenter is enabled");
                }
                else if (config.ConfigCenter.Type.Equals("Consul", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(config.ConfigCenter.Consul.Address))
                    {
                        result.Errors.Add("ConfigCenter.Consul.Address cannot be empty when ConfigCenter.Type is Consul");
                    }
                    else if (!Uri.TryCreate(config.ConfigCenter.Consul.Address, UriKind.Absolute, out _))
                    {
                        result.Errors.Add($"ConfigCenter.Consul.Address is invalid URL: {config.ConfigCenter.Consul.Address}");
                    }

                    if (string.IsNullOrWhiteSpace(config.ConfigCenter.Consul.ConfigPrefix))
                    {
                        result.Errors.Add("ConfigCenter.Consul.ConfigPrefix cannot be empty when ConfigCenter.Type is Consul");
                    }

                    if (config.ConfigCenter.Consul.RefreshIntervalSeconds <= 0)
                    {
                        result.Errors.Add("ConfigCenter.Consul.RefreshIntervalSeconds must be greater than 0");
                    }
                }
                else
                {
                    result.Warnings.Add($"Unknown ConfigCenter.Type: {config.ConfigCenter.Type}");
                }
            }

            result.IsValid = result.Errors.Count == 0;
            return result;
        }

        /// <summary>
        /// 获取应用爬虫配置的验证错误信息和警告信息.
        /// </summary>
        /// <param name="config">要验证的应用爬虫配置实例.</param>
        /// <returns>验证错误信息和警告信息的合并列表.</returns>
        public IEnumerable<string> GetValidationErrors(AppCrawlerConfig config)
        {
            var result = this.Validate(config);
            return result.Errors.Concat(result.Warnings);
        }

        /// <summary>
        /// 验证日志级别是否有效.
        /// </summary>
        /// <param name="logLevel">日志级别.</param>
        /// <param name="configPath">配置路径.</param>
        /// <param name="validLogLevels">有效日志级别数组.</param>
        /// <param name="result">验证结果.</param>
        private static void ValidateLogLevel(string logLevel, string configPath, string[] validLogLevels, ValidationResult result)
        {
            if (string.IsNullOrWhiteSpace(logLevel))
            {
                result.Errors.Add($"{configPath} cannot be empty");
                return;
            }

            if (!validLogLevels.Contains(logLevel, StringComparer.OrdinalIgnoreCase))
            {
                result.Errors.Add($"{configPath} contains invalid log level: '{logLevel}'. Valid levels: {string.Join(", ", validLogLevels)}");
            }
        }
    }
}