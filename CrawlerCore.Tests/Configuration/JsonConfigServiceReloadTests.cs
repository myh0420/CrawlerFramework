using CrawlerFramework.CrawlerCore.Configuration;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// 运行期重载的语义：读不出来必须保留当前配置。
/// 之前的重载一律走 LoadConfigAsync（"读不出来就退回默认"），于是用户手改 appsettings.json
/// 少写一个逗号 → 文件监听触发重载 → 内存里的配置被换成默认值（字段抽取规则全丢）
/// → 页面点「从文件重载」还回 200「已重新载入」→ 再点保存就把默认值写回文件。
/// 这组用例钉住"文件坏了不能拿默认值顶替"。
/// </summary>
public sealed class JsonConfigServiceReloadTests
{
    private const string GoodConfig = """
    {
      "crawlerConfig": {
        "Basic": { "maxConcurrentTasks": 7, "maxPages": 1234 },
        "Parsing": {
          "SelectorExtraction": {
            "enabled": true,
            "rules": [ { "name": "title", "css": "h1" } ]
          }
        }
      }
    }
    """;

    /// <summary>
    /// 少一个逗号：这是手改配置最常见的一类错误，也是最容易被"退回默认"掩盖的一类。
    /// </summary>
    private const string BrokenConfig = """
    {
      "crawlerConfig": {
        "Basic": { "maxConcurrentTasks": 7 "maxPages": 1234 }
      }
    }
    """;

    [Fact]
    public async Task TryReloadAsync_ValidFile_ReplacesConfigAndRaisesConfigChanged()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, GoodConfig);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var changedCount = 0;
            service.ConfigChanged += (_, _) => changedCount++;

            // 改成另一份合法配置
            await File.WriteAllTextAsync(path, GoodConfig.Replace("\"maxPages\": 1234", "\"maxPages\": 99"));

            var result = await service.TryReloadAsync();

            Assert.True(result.Success);
            Assert.False(result.KeptPreviousConfig);
            Assert.Empty(result.Errors);
            Assert.Equal(1, changedCount);
            Assert.Equal(99, service.GetCurrentConfig().CrawlerConfig.Basic.MaxPages);
            Assert.Null(service.LastReloadError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TryReloadAsync_BrokenJson_KeepsPreviousConfigAndReportsError()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, GoodConfig);
            var service = new JsonConfigService(null, null, null, path);
            var loaded = await service.LoadConfigAsync();
            Assert.Equal(7, loaded.CrawlerConfig.Basic.MaxConcurrentTasks);

            var changedCount = 0;
            service.ConfigChanged += (_, _) => changedCount++;

            await File.WriteAllTextAsync(path, BrokenConfig);
            var result = await service.TryReloadAsync();

            Assert.False(result.Success);
            Assert.True(result.KeptPreviousConfig);
            Assert.NotEmpty(result.Errors);

            // 关键断言：用户配的东西还在，没有被默认值顶替
            var current = service.GetCurrentConfig();
            Assert.Equal(7, current.CrawlerConfig.Basic.MaxConcurrentTasks);
            Assert.Equal(1234, current.CrawlerConfig.Basic.MaxPages);
            Assert.Single(current.CrawlerConfig.Parsing.SelectorExtraction.Rules);

            // 失败不该触发"配置变了"：解析器等消费者不该被一份坏文件惊动
            Assert.Equal(0, changedCount);
            Assert.NotNull(service.LastReloadError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SyncWithDiskAsync_BrokenFile_KeepsGoodConfigInsteadOfResettingToDefault()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, GoodConfig);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            await File.WriteAllTextAsync(path, BrokenConfig);

            // 这条路径就是"另一个入口或手改把文件写坏后，页面第一次 GET"的情形
            var revision = await service.SyncWithDiskAsync();

            Assert.NotEqual(CrawlerFramework.CrawlerEntity.Configuration.ConfigFileRevision.Missing, revision);
            Assert.Equal(7, service.GetCurrentConfig().CrawlerConfig.Basic.MaxConcurrentTasks);
            Assert.Equal(1234, service.GetCurrentConfig().CrawlerConfig.Basic.MaxPages);
            Assert.NotNull(service.LastReloadError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TryReloadAsync_BrokenThenFixed_SucceedsAndClearsError()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, GoodConfig);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            await File.WriteAllTextAsync(path, BrokenConfig);
            Assert.False((await service.TryReloadAsync()).Success);
            Assert.NotNull(service.LastReloadError);

            // 用户把逗号补回来
            await File.WriteAllTextAsync(path, GoodConfig.Replace("\"maxPages\": 1234", "\"maxPages\": 55"));
            var result = await service.TryReloadAsync();

            Assert.True(result.Success);
            Assert.Null(service.LastReloadError);
            Assert.Equal(55, service.GetCurrentConfig().CrawlerConfig.Basic.MaxPages);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveConfigAsync_OverBrokenFile_BacksUpOriginalAndWritesValidFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, GoodConfig);
            var service = new JsonConfigService(null, null, null, path);
            var loaded = await service.LoadConfigAsync();

            await File.WriteAllTextAsync(path, BrokenConfig);

            // 坏文件时保存不能 500：否则用户既读不出来也写不回去，彻底锁死在这份文件上
            await service.SaveConfigAsync(loaded);

            Assert.NotNull(service.LastBrokenBackupPath);
            Assert.True(File.Exists(service.LastBrokenBackupPath), "原文件必须被原样备份，不能悄悄丢掉");
            Assert.Equal(BrokenConfig, await File.ReadAllTextAsync(service.LastBrokenBackupPath!));

            // 写回去的是一份合法配置，而且值就是我们手上这份（能重新加载成功即证明语法正常）
            var reload = await service.TryReloadAsync();
            Assert.True(reload.Success);
            Assert.Empty(reload.Errors);
            Assert.Equal(7, service.GetCurrentConfig().CrawlerConfig.Basic.MaxConcurrentTasks);
            Assert.Equal(1234, service.GetCurrentConfig().CrawlerConfig.Basic.MaxPages);

            // 保存之后"文件读不出来"的状态应当解除
            Assert.Null(service.LastReloadError);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
