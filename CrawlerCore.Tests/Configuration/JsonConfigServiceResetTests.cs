using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// "恢复默认"的备份与撤回语义。
/// 这个按钮在「基础」页底部、样式是最不起眼的 secondary，点下去却会把字段抽取规则、域名白名单、
/// 代理列表、种子网址（都在别的标签页）一起抹掉，而且原来既没有备份也没有撤回。
/// 这组用例钉住三件事：恢复前必须有备份、备份失败不许恢复、恢复完能撤回。
/// </summary>
public sealed class JsonConfigServiceResetTests
{
    private const string ConfiguredJson = """
    {
      "Logging": { "LogLevel": { "Default": "Information" }, "File": { "Path": "logs/app.log" } },
      "Monitor": { "ApiToken": "token-keep-me" },
      "crawlerConfig": {
        "Basic": { "maxConcurrentTasks": 7, "maxPages": 1234 },
        "Domains": { "allowedDomains": [ "a.com", "b.com" ] },
        "Seeds": { "seedUrls": [ "https://a.com/" ] },
        "Proxy": { "proxyUrls": [ "http://127.0.0.1:8080" ] },
        "Parsing": {
          "SelectorExtraction": {
            "enabled": true,
            "rules": [ { "name": "title", "css": "h1" }, { "name": "price", "css": ".price" } ]
          }
        }
      }
    }
    """;

    [Fact]
    public async Task ResetToDefaultAsync_BacksUpCurrentFileThenWritesDefaults()
    {
        var path = NewConfigPath();

        try
        {
            await File.WriteAllTextAsync(path, ConfiguredJson);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var changedCount = 0;
            service.ConfigChanged += (_, _) => changedCount++;

            var result = await service.ResetToDefaultAsync();

            Assert.True(result.Success);
            Assert.Empty(result.Errors);
            Assert.False(result.KeptPreviousConfig);
            Assert.Equal(1, changedCount);

            // 备份必须存在，且内容就是恢复之前那一份（用户手写的东西一处都不能少）
            Assert.NotNull(result.BackupPath);
            Assert.True(File.Exists(result.BackupPath));
            Assert.Equal(ConfiguredJson, await File.ReadAllTextAsync(result.BackupPath!));
            Assert.Equal(result.BackupPath, service.LastResetBackupPath);

            // 文件里已经是默认值
            var expectedDefault = new AppCrawlerConfig().CrawlerConfig.Basic.MaxConcurrentTasks;
            Assert.Equal(expectedDefault, service.GetCurrentConfig().CrawlerConfig.Basic.MaxConcurrentTasks);
            Assert.Empty(service.GetCurrentConfig().CrawlerConfig.Parsing.SelectorExtraction.Rules);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task ResetToDefaultAsync_KeepsKeysOutsideCrawlerConfig()
    {
        var path = NewConfigPath();

        try
        {
            await File.WriteAllTextAsync(path, ConfiguredJson);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            await service.ResetToDefaultAsync();

            // 令牌和文件日志不在 AppCrawlerConfig 里：恢复默认如果整份覆盖，等于把鉴权静默关掉
            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("token-keep-me", text);
            Assert.Contains("logs/app.log", text);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task ResetToDefaultAsync_FileMissing_WritesDefaultsWithoutBackup()
    {
        var path = NewConfigPath();

        try
        {
            // 不调 LoadConfigAsync：它会在文件不存在时先写一份默认配置出来，
            // 那时"文件还不存在"这个前提就没了（真实运行时文件基本总是存在的）
            var service = new JsonConfigService(null, null, null, path);

            var result = await service.ResetToDefaultAsync();

            Assert.True(result.Success);
            Assert.Null(result.BackupPath);
            Assert.Null(service.LastResetBackupPath);
            Assert.True(File.Exists(path));
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task RestoreFromResetBackupAsync_PutsBackPreviousContentAndClearsRecord()
    {
        var path = NewConfigPath();

        try
        {
            await File.WriteAllTextAsync(path, ConfiguredJson);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var reset = await service.ResetToDefaultAsync();
            Assert.True(reset.Success);

            var restore = await service.RestoreFromResetBackupAsync();

            Assert.True(restore.Success);
            Assert.Equal(7, service.GetCurrentConfig().CrawlerConfig.Basic.MaxConcurrentTasks);
            Assert.Equal(2, service.GetCurrentConfig().CrawlerConfig.Parsing.SelectorExtraction.Rules.Count);
            Assert.Equal(new[] { "a.com", "b.com" }, service.GetCurrentConfig().CrawlerConfig.Domains.AllowedDomains);

            // 撤回成功后记录清空：备份文件还在磁盘上，但同一个按钮不该凭空再撤一次
            Assert.Null(service.LastResetBackupPath);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task RestoreFromResetBackupAsync_WithoutPreviousReset_ReportsError()
    {
        var path = NewConfigPath();

        try
        {
            await File.WriteAllTextAsync(path, ConfiguredJson);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var restore = await service.RestoreFromResetBackupAsync();

            Assert.False(restore.Success);
            Assert.True(restore.KeptPreviousConfig);
            Assert.NotEmpty(restore.Errors);

            // 不能因为"没有可撤回的"就把现有配置弄坏
            Assert.Equal(7, service.GetCurrentConfig().CrawlerConfig.Basic.MaxConcurrentTasks);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task RestoreFromResetBackupAsync_BackupDeleted_ReportsErrorAndKeepsDefaults()
    {
        var path = NewConfigPath();

        try
        {
            await File.WriteAllTextAsync(path, ConfiguredJson);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var reset = await service.ResetToDefaultAsync();
            File.Delete(reset.BackupPath!);

            var restore = await service.RestoreFromResetBackupAsync();

            Assert.False(restore.Success);
            Assert.NotEmpty(restore.Errors);
            Assert.Contains("备份文件已不存在", restore.Errors[0]);
            Assert.Equal(new AppCrawlerConfig().CrawlerConfig.Basic.MaxConcurrentTasks, service.GetCurrentConfig().CrawlerConfig.Basic.MaxConcurrentTasks);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task ResetToDefaultAsync_TwiceInARow_KeepsBothBackups()
    {
        var path = NewConfigPath();

        try
        {
            await File.WriteAllTextAsync(path, ConfiguredJson);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var first = await service.ResetToDefaultAsync();
            var second = await service.ResetToDefaultAsync();

            Assert.True(first.Success);
            Assert.True(second.Success);

            // 时间戳只到秒：同一秒内连点两次会撞名，撞名不能变成"备份失败、恢复默认做不成"
            Assert.NotEqual(first.BackupPath, second.BackupPath);
            Assert.True(File.Exists(first.BackupPath));
            Assert.True(File.Exists(second.BackupPath));

            // 第二次恢复默认之前，文件已经是默认值了，所以第二份备份是那份默认配置
            Assert.Equal(ConfiguredJson, await File.ReadAllTextAsync(first.BackupPath!));
        }
        finally
        {
            CleanUp(path);
        }
    }

    private static string NewConfigPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "appsettings.json");
    }

    private static void CleanUp(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
