using CrawlerFramework.CrawlerCore.Configuration;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// JsonConfigService 的配置文件监听：默认路径是裸文件名 "appsettings.json"，
/// 之前直接把它交给 FileSystemWatcher 会抛 FileNotFoundException，导致任何解析 IConfigService
/// 的宿主（如 CrawlerMonitor）在构造控制器时 500。
/// </summary>
public sealed class JsonConfigServiceTests
{
    [Fact]
    public void WatchConfigFile_BareFileName_DoesNotThrow()
    {
        var service = new JsonConfigService(null, null, null, "appsettings.json");

        // 修复前这里抛 FileNotFoundException: Error reading the  directory
        service.WatchConfigFile();
    }

    [Fact]
    public void WatchConfigFile_MissingDirectory_DoesNotThrow()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"no-such-dir-{Guid.NewGuid():N}", "appsettings.json");
        var service = new JsonConfigService(null, null, null, missing);

        service.WatchConfigFile();
    }

    [Fact]
    public async Task LoadConfigAsync_AbsolutePath_RoundTripsAndCreatesFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"crawler-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            var service = new JsonConfigService(null, null, null, path);

            var loaded = await service.LoadConfigAsync();
            Assert.NotNull(loaded);
            Assert.True(File.Exists(path), "配置不存在时应落一份默认配置，方便用户直接改");

            var json = await File.ReadAllTextAsync(path);
            Assert.Contains("crawlerConfig", json);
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