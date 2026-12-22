// <copyright file="ConfigServiceFactoryTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// <see cref="ConfigServiceFactory"/> 创建 JSON 配置服务时的两个"丢东西"问题.
/// </summary>
/// <remarks>
/// <para>修前：宿主在 DI 构建期同步读了一份 appsettings（<c>LoadConfigAsync()</c>），但工厂建新实例时只用了它
/// 判断"要不要走 Consul"，JsonConfigService 分支拿到的是全新对象——于是
/// <c>IConfigService.GetCurrentConfig()</c> 整个进程返回默认值，<c>/api/config</c> 页看到的就是默认值，
/// 而 binder 那条路读的是真配置。同一个进程里两套参数。</para>
/// <para>修前还丢了 <c>configPath</c>：新实例的默认路径是相对当前工作目录的 <c>appsettings.json</c>，
/// 和宿主实际加载的那份可能不是同一个文件。</para>
/// </remarks>
public sealed class ConfigServiceFactoryTests
{
    /// <summary>
    /// 已经加载好的配置必须交给最终实例，不能在工厂里丢掉.
    /// </summary>
    [Fact]
    public void CreateConfigService_JsonBackend_KeepsLoadedConfig()
    {
        var localConfig = new AppCrawlerConfig();
        localConfig.CrawlerConfig.Storage.ApiIndexRetention.Enabled = true;
        localConfig.CrawlerConfig.Storage.ApiIndexRetention.RetentionDays = 7;
        localConfig.CrawlerConfig.Storage.FileSystemPath = "D:\\some\\data";

        var service = ConfigServiceFactory.CreateConfigService(NullLoggerFactory.Instance, null, localConfig);
        var current = service.GetCurrentConfig();

        Assert.True(current.CrawlerConfig.Storage.ApiIndexRetention.Enabled);
        Assert.Equal(7, current.CrawlerConfig.Storage.ApiIndexRetention.RetentionDays);
        Assert.Equal("D:\\some\\data", current.CrawlerConfig.Storage.FileSystemPath);
    }

    /// <summary>
    /// 传进去的配置文件路径必须被记住：不带参数 reload 时读的就得是这一份.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task CreateConfigService_KeepsConfigPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"crawler-factory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");
        await File.WriteAllTextAsync(
            path,
            """{ "crawlerConfig": { "storage": { "apiIndexRetention": { "enabled": true, "retentionDays": 7 } } } }""");

        try
        {
            var service = ConfigServiceFactory.CreateConfigService(NullLoggerFactory.Instance, null, null, path);

            var reloaded = await service.LoadConfigAsync();

            Assert.True(reloaded.CrawlerConfig.Storage.ApiIndexRetention.Enabled);
            Assert.Equal(7, reloaded.CrawlerConfig.Storage.ApiIndexRetention.RetentionDays);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
