using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerStorage;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// 默认数据目录测试。原先默认值是相对路径 "crawler_data"，在仓库目录里跑一次就会
/// 生成一堆运行时状态文件（曾长期被 git 跟踪），这里钉住"默认落到用户本地应用数据目录"。
/// </summary>
public sealed class CrawlerDefaultsTests : IDisposable
{
    private readonly string? originalOverride = Environment.GetEnvironmentVariable(CrawlerDefaults.DataDirectoryEnvironmentVariable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(CrawlerDefaults.DataDirectoryEnvironmentVariable, this.originalOverride);
    }

    [Fact]
    public void DataDirectory_IsAbsolute_AndNotRelativeToWorkingDirectory()
    {
        Environment.SetEnvironmentVariable(CrawlerDefaults.DataDirectoryEnvironmentVariable, null);

        var directory = CrawlerDefaults.DataDirectory;

        Assert.True(Path.IsPathRooted(directory), $"默认数据目录必须是绝对路径，实际为 {directory}");
        Assert.False(directory.StartsWith("crawler_data", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SqliteAndFileSystemPaths_AreUnderDataDirectory()
    {
        Environment.SetEnvironmentVariable(CrawlerDefaults.DataDirectoryEnvironmentVariable, null);

        var directory = CrawlerDefaults.DataDirectory;

        Assert.StartsWith(directory, CrawlerDefaults.SqliteDatabasePath, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(directory, CrawlerDefaults.FileSystemDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(CrawlerDefaults.SqliteDatabasePath, CrawlerDefaults.FileSystemDirectory);
    }

    [Fact]
    public void DataDirectory_HonorsEnvironmentOverride()
    {
        var overridden = Path.Combine(Path.GetTempPath(), $"crawler-data-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(CrawlerDefaults.DataDirectoryEnvironmentVariable, overridden);

        Assert.Equal(Path.GetFullPath(overridden), CrawlerDefaults.DataDirectory);
        Assert.Equal(Path.Combine(Path.GetFullPath(overridden), "crawler_data.db"), CrawlerDefaults.SqliteDatabasePath);
    }

    [Fact]
    public void FileSystemStorage_NullBaseDirectory_UsesDefaultDataDirectory()
    {
        Environment.SetEnvironmentVariable(CrawlerDefaults.DataDirectoryEnvironmentVariable, null);

        var defaultRoot = CrawlerDefaults.FileSystemDirectory;
        var existedBefore = Directory.Exists(defaultRoot);

        var storage = new FileSystemStorage(null, null);

        Assert.True(Directory.Exists(defaultRoot), "默认目录应被创建");
        Assert.NotNull(storage);

        if (!existedBefore)
        {
            Directory.Delete(defaultRoot, recursive: true);
        }
    }
}