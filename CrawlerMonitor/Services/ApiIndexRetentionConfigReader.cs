// <copyright file="ApiIndexRetentionConfigReader.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// 读取接口索引保留配置，并把"文件后端常驻内存"这件事算进默认上限.
/// </summary>
/// <remarks>
/// 定时清理（<see cref="ApiIndexRetentionHostedService"/>）与手动端点（prune / reindex）必须用同一套默认值，
/// 否则运维在端点上看到的数字和后台实际执行的不一样。
/// </remarks>
public static class ApiIndexRetentionConfigReader
{
    /// <summary>
    /// 配置节路径.
    /// </summary>
    public const string ConfigSectionPath = "crawlerConfig:Storage:ApiIndexRetention";

    /// <summary>
    /// 读取配置，未配置时返回 null（调用方按"没开"处理）.
    /// </summary>
    /// <param name="configuration">应用配置.</param>
    /// <param name="storageProvider">存储提供程序，用来判定是否文件后端.</param>
    /// <param name="logger">日志；用于回报被当成"未配置"的 null/空值键.</param>
    /// <returns>收敛后的配置；整节缺失时返回 null.</returns>
    /// <remarks>
    /// 用 <see cref="TolerantConfigurationBinding.GetTolerant{T}"/> 而不是直接的 <c>Get&lt;T&gt;()</c>：
    /// 显式写 <c>"maxEntries": null</c> 会让 <c>int</c> 绑定抛异常并打死整个宿主（实测），
    /// 而这种写法的本意就是"用默认值"。
    /// </remarks>
    public static ApiIndexRetentionConfig? Read(
        IConfiguration? configuration,
        IStorageProvider? storageProvider,
        ILogger? logger = null)
    {
        if (configuration == null)
        {
            return null;
        }

        var section = configuration.GetSection(ConfigSectionPath);
        if (!section.Exists())
        {
            return null;
        }

        var options = configuration.GetTolerant<ApiIndexRetentionConfig>(ConfigSectionPath, logger)
            ?? new ApiIndexRetentionConfig();
        var explicitMax = section["maxEntries"];
        options.MaxEntries = ApiIndexRetentionDefaults.ResolveMaxEntries(
            options.MaxEntries,
            !string.IsNullOrWhiteSpace(explicitMax),
            storageProvider is CrawlerFramework.CrawlerStorage.FileSystemStorage);

        return options;
    }
}