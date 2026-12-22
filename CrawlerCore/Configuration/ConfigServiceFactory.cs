// <copyright file="ConfigServiceFactory.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Configuration
{
    using System;
    using System.IO;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Consul;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 配置服务工厂类.
    /// </summary>
    public static class ConfigServiceFactory
    {
        /// <summary>
        /// 创建配置服务实例，根据配置中心是否启用自动选择JsonConfigService或ConsulConfigService.
        /// </summary>
        /// <param name="loggerFactory">日志工厂实例.</param>
        /// <param name="validator">配置验证器实例（可选）.</param>
        /// <param name="localConfig">本地配置实例（可选）.</param>
        /// <param name="configPath">配置文件路径（可选，默认 appsettings.json）：必须传给 JsonConfigService，
        /// 否则它的默认路径是相对当前工作目录的裸文件名，和宿主实际读的那份对不上.</param>
        /// <returns>配置服务实例.</returns>
        public static IConfigService CreateConfigService(
            ILoggerFactory loggerFactory,
            IConfigValidator? validator = null,
            AppCrawlerConfig? localConfig = null,
            string configPath = "appsettings.json")
        {
            var logger = loggerFactory.CreateLogger<JsonConfigService>();
            validator ??= new ConfigValidator();
            localConfig ??= new AppCrawlerConfig();

            // 如果配置中心已启用，使用ConsulConfigService，否则使用JsonConfigService
            if (localConfig.ConfigCenter != null && localConfig.ConfigCenter.Enabled)
            {
                return new ConsulConfigService(loggerFactory.CreateLogger<ConsulConfigService>(), validator, localConfig);
            }

            // 把已经加载好的 localConfig 一起交出去：以前这里是 new JsonConfigService(logger, validator, null)，
            // 新实例的 currentConfig 停在默认值上，而且默认路径也不对——结果是 IConfigService.GetCurrentConfig()
            // 整个进程都返回默认配置（/api/config 页看到的就是它），appsettings 里写的值只在 binder 那条路上生效。
            return new JsonConfigService(logger, validator, null, configPath, localConfig);
        }
    }
}