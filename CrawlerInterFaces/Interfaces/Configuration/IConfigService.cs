// <copyright file="IConfigService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration
{
    using System;
    using System.IO;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Consul;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 配置服务接口，定义了加载、保存和获取配置的方法.
    /// </summary>
    public interface IConfigService
    {
        /// <summary>
        /// 配置改变事件，当配置发生变化时触发.
        /// </summary>
        event EventHandler<ConfigChangedEventArgs> ConfigChanged;

        /// <summary>
        /// 异步加载配置.
        /// </summary>
        /// <param name="configPath">配置文件路径（可选，仅适用于文件配置服务）.</param>
        /// <returns>应用爬虫配置实例.</returns>
        Task<AppCrawlerConfig> LoadConfigAsync(string? configPath = null);

        /// <summary>
        /// 异步保存配置.
        /// </summary>
        /// <param name="config">要保存的应用爬虫配置实例.</param>
        /// <param name="configPath">配置文件路径（可选，仅适用于文件配置服务）.</param>
        /// <returns>任务.</returns>
        Task SaveConfigAsync(AppCrawlerConfig config, string? configPath = null);

        /// <summary>
        /// 获取当前配置实例.
        /// </summary>
        /// <returns>当前应用爬虫配置实例.</returns>
        AppCrawlerConfig GetCurrentConfig();

        /// <summary>
        /// 与"配置的权威来源"对齐一次：文件配置服务会在文件被改动时重新加载，其它实现直接返回当前版本号.
        /// </summary>
        /// <returns>对齐之后的配置版本号（用于判断别人有没有在你之后改过）.</returns>
        /// <remarks>
        /// 默认实现返回 <see cref="ConfigFileRevision.Missing"/> 且不做事：Consul 之类的实现没有本地文件，
        /// 拿不到"别人改过"这个信号，宁可明说拿不到（版本号 missing），也不要编一个假版本号让冲突检测失效。
        /// </remarks>
        Task<string> SyncWithDiskAsync() => Task.FromResult(ConfigFileRevision.Missing);
    }
}
