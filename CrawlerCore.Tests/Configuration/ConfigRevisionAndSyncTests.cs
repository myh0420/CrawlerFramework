using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// 配置版本号与"与磁盘对齐"：双入口（桌面壳 + 网页）各跑一个进程写同一份 appsettings.json 时，
/// 过去的三个源对不上——配置页 GET 读进程内存、解析器读 IConfiguration（跟文件）、保存又拿内存整份覆盖文件，
/// 于是 A 存完后 B 一保存就把 A 的改动抹掉，而 B 的界面还一直显示旧值。
/// 这组用例把"发现文件被改了就重载、重载了要通知、没改就别白读"钉住。
/// </summary>
public sealed class ConfigRevisionAndSyncTests
{
    private const string ConfigWithMinScore055 = """
    {
      "crawlerConfig": {
        "Parsing": {
          "SelectorExtraction": {
            "enabled": true,
            "minScore": 0.55,
            "rules": [ { "name": "title", "css": "h1" } ]
          }
        }
      }
    }
    """;

    private const string ConfigWithMinScore075 = """
    {
      "crawlerConfig": {
        "Parsing": {
          "SelectorExtraction": {
            "enabled": true,
            "minScore": 0.75,
            "rules": [ { "name": "title", "css": "h1" } ]
          }
        }
      }
    }
    """;

    [Fact]
    public void Compute_MissingFile_ReturnsMissing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"no-such-{Guid.NewGuid():N}.json");

        Assert.Equal(ConfigFileRevision.Missing, ConfigFileRevision.Compute(path));
    }

    [Fact]
    public void Compute_SameContent_SameRevision_DifferentContent_DifferentRevision()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"revision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            File.WriteAllText(path, ConfigWithMinScore055);
            var first = ConfigFileRevision.Compute(path);
            var again = ConfigFileRevision.Compute(path);

            Assert.Equal(first, again);
            Assert.True(first.Length == 16, "版本号是 SHA256 前 8 字节的十六进制，固定 16 位");
            Assert.NotEqual(ConfigFileRevision.Missing, first);

            File.WriteAllText(path, ConfigWithMinScore075);

            Assert.NotEqual(first, ConfigFileRevision.Compute(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SyncWithDiskAsync_FileChangedElsewhere_ReloadsAndRaisesConfigChanged()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, ConfigWithMinScore055);

            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();
            var before = await service.SyncWithDiskAsync();

            var changedCount = 0;
            service.ConfigChanged += (_, _) => changedCount++;

            // 模拟另一个入口（另一个进程）保存：文件内容变成 minScore=0.75
            await File.WriteAllTextAsync(path, ConfigWithMinScore075);

            var after = await service.SyncWithDiskAsync();

            Assert.NotEqual(before, after);
            Assert.Equal(1, changedCount);
            Assert.Equal(0.75, service.GetCurrentConfig().CrawlerConfig.Parsing.SelectorExtraction.MinScore);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SyncWithDiskAsync_FileUnchanged_DoesNotReloadOrNotify()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, ConfigWithMinScore055);

            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var changedCount = 0;
            service.ConfigChanged += (_, _) => changedCount++;

            var first = await service.SyncWithDiskAsync();
            var second = await service.SyncWithDiskAsync();

            Assert.Equal(first, second);
            Assert.Equal(0, changedCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SaveConfigAsync_ThenSync_DoesNotTreatOwnWriteAsConflict()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            await File.WriteAllTextAsync(path, ConfigWithMinScore055);

            var service = new JsonConfigService(null, null, null, path);
            var loaded = await service.LoadConfigAsync();
            var beforeSave = await service.SyncWithDiskAsync();

            loaded.CrawlerConfig.Parsing.SelectorExtraction.MinScore = 0.65;
            await service.SaveConfigAsync(loaded);

            // SaveConfigAsync 自己会发一次 ConfigChanged（既有行为），所以从保存之后才开始计数
            var changedCount = 0;
            service.ConfigChanged += (_, _) => changedCount++;

            var afterSave = await service.SyncWithDiskAsync();

            // 自己刚写的这一份：版本变了（页面要拿去当新基线），但不能再重载一次、也不该报冲突
            Assert.NotEqual(beforeSave, afterSave);
            Assert.Equal(0, changedCount);

            // 再模拟另一个入口改文件：这时才应该重载并通知
            await File.WriteAllTextAsync(path, ConfigWithMinScore075);
            var afterOtherProcess = await service.SyncWithDiskAsync();

            Assert.NotEqual(afterSave, afterOtherProcess);
            Assert.Equal(1, changedCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
