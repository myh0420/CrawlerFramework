using CrawlerFramework.CrawlerCore.Configuration;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// "从文件重载"要说清这次到底变了什么。
/// 以前只回一句"已从配置文件重新载入"：用户手改完文件点一下，既看不出生效没有，
/// 也看不出是不是顺带把别处也改了。这组用例钉住节级清单的口径。
/// </summary>
public sealed class ConfigChangedSectionsTests
{
    private const string Base = """
    {
      "Logging": { "LogLevel": { "Default": "Information" } },
      "crawlerConfig": {
        "Basic": { "maxConcurrentTasks": 7, "maxPages": 1000 },
        "Domains": { "allowedDomains": [ "a.com" ] },
        "Seeds": { "seedUrls": [ "https://a.com/" ] },
        "Parsing": { "SelectorExtraction": { "enabled": true, "rules": [ { "name": "title", "css": "h1" } ] } }
      }
    }
    """;

    [Fact]
    public async Task TryReloadAsync_OnlyBasicChanged_ReportsOnlyBasic()
    {
        var path = NewPath();

        try
        {
            await File.WriteAllTextAsync(path, Base);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            await File.WriteAllTextAsync(path, Base.Replace("\"maxConcurrentTasks\": 7", "\"maxConcurrentTasks\": 9"));
            var result = await service.TryReloadAsync();

            Assert.True(result.Success);
            Assert.Equal(["Basic"], result.ChangedSections);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task TryReloadAsync_SameContent_ReportsNoChange()
    {
        var path = NewPath();

        try
        {
            await File.WriteAllTextAsync(path, Base);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            // 原样再写一遍：文件没变，重载成功但不该报出任何"变化"
            await File.WriteAllTextAsync(path, Base);
            var result = await service.TryReloadAsync();

            Assert.True(result.Success);
            Assert.Empty(result.ChangedSections);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task TryReloadAsync_RulesChanged_ReportsParsing()
    {
        var path = NewPath();

        try
        {
            await File.WriteAllTextAsync(path, Base);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            await File.WriteAllTextAsync(
                path,
                Base.Replace(
                    "{ \"name\": \"title\", \"css\": \"h1\" }",
                    "{ \"name\": \"title\", \"css\": \"h1\" }, { \"name\": \"price\", \"css\": \".price\" }"));

            var result = await service.TryReloadAsync();

            Assert.True(result.Success);
            Assert.Equal(["Parsing"], result.ChangedSections);
            Assert.Equal(2, service.GetCurrentConfig().CrawlerConfig.Parsing.SelectorExtraction.Rules.Count);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task TryReloadAsync_TopLevelLoggingChanged_ReportsLogging()
    {
        var path = NewPath();

        try
        {
            await File.WriteAllTextAsync(path, Base);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            // Logging 不在 CrawlerConfig 里，但它确实会被重载改掉，漏报等于假装没发生
            await File.WriteAllTextAsync(path, Base.Replace("\"Default\": \"Information\"", "\"Default\": \"Debug\""));
            var result = await service.TryReloadAsync();

            Assert.True(result.Success);
            Assert.Equal(["Logging"], result.ChangedSections);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task TryReloadAsync_MultipleSectionsChanged_ReportsAll()
    {
        var path = NewPath();

        try
        {
            await File.WriteAllTextAsync(path, Base);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var changed = Base
                .Replace("\"maxPages\": 1000", "\"maxPages\": 2000")
                .Replace("\"a.com\"", "\"a.com\", \"b.com\"")
                .Replace("\"https://a.com/\"", "\"https://a.com/\", \"https://b.com/\"");

            await File.WriteAllTextAsync(path, changed);
            var result = await service.TryReloadAsync();

            Assert.True(result.Success);
            Assert.Equal(["Basic", "Domains", "Seeds"], result.ChangedSections);
        }
        finally
        {
            CleanUp(path);
        }
    }

    [Fact]
    public async Task ResetToDefaultAsync_ReportsWhichSectionsWereCleared()
    {
        var path = NewPath();

        try
        {
            await File.WriteAllTextAsync(path, Base);
            var service = new JsonConfigService(null, null, null, path);
            await service.LoadConfigAsync();

            var result = await service.ResetToDefaultAsync();

            Assert.True(result.Success);

            // 恢复默认清掉的是这几节：基础数值、域名、种子、字段规则
            Assert.Contains("Basic", result.ChangedSections);
            Assert.Contains("Domains", result.ChangedSections);
            Assert.Contains("Seeds", result.ChangedSections);
            Assert.Contains("Parsing", result.ChangedSections);
        }
        finally
        {
            CleanUp(path);
        }
    }

    private static string NewPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sections-{Guid.NewGuid():N}");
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
