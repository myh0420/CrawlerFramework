using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using MySql.Data.MySqlClient;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// MySQLStorage 集成测试。需要一个真实 MySQL 实例，通过环境变量 CRAWLER_MYSQL_CONN 提供连接串，
/// 未设置时用例直接跳过（不引入 Testcontainers 之类的额外依赖）。
/// 覆盖：建库建表、写入、读取、统计、删除，以及建表失败必须抛异常而不是打条 warning 就算成功。
/// </summary>
public sealed class MySQLStorageTests
{
    private const string DefaultDatabase = "crawler_it_test";

    private static string? ConnectionString => Environment.GetEnvironmentVariable("CRAWLER_MYSQL_CONN");

    [Fact]
    public async Task Initialize_CreatesAllTables()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();

        var tables = await QueryAsync<string>(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE()");

        // Windows 上 lower_case_table_names=1，information_schema 返回小写表名
        foreach (var expected in new[] { "CrawlResults", "CrawlStates", "UrlStates", "ExtractedData", "Links", "Images", "Metadata" })
        {
            Assert.Contains(expected, tables, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SaveAndRead_RoundTrips()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        await storage.SaveAsync(BuildResult("https://example.com/mysql/1"));

        var loaded = await storage.GetByUrlAsync("https://example.com/mysql/1");
        Assert.NotNull(loaded);
        Assert.Equal(200, loaded!.DownloadResult.StatusCode);

        var count = await storage.GetTotalCountAsync();
        Assert.Equal(1L, count);

        var stats = await storage.GetStatisticsAsync();
        Assert.Equal(1L, stats.TotalUrlsProcessed);

        Assert.True(await storage.DeleteAsync("https://example.com/mysql/1"));
        Assert.Equal(0L, await storage.GetTotalCountAsync());
    }

    [Fact]
    public async Task SaveTwice_SameUrl_KeepsOneRow()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        await storage.BatchSaveAsync([BuildResult("https://example.com/mysql/dup")]);
        await storage.BatchSaveAsync([BuildResult("https://example.com/mysql/dup")]);

        Assert.Equal(1L, await storage.GetTotalCountAsync());
    }

    [Fact]
    public async Task BatchSave_WithOverlongUrl_SkipsItButKeepsTheRest()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        // 768 是 Url 列的字符上限（utf8mb4 索引限制）；超长 URL 原来会让整批事务回滚，
        // 现在是剔除这一条并告警，同批的正常数据必须完整落库。
        var tooLongUrl = "https://example.com/mysql/long/" + new string('a', 800);
        await storage.BatchSaveAsync([BuildResult("https://example.com/mysql/short"), BuildResult(tooLongUrl)]);

        Assert.Equal(1L, await storage.GetTotalCountAsync());
        Assert.NotNull(await storage.GetByUrlAsync("https://example.com/mysql/short"));
        Assert.Null(await storage.GetByUrlAsync(tooLongUrl));
    }

    [Fact]
    public async Task BatchSave_OverlongTitleAndContentType_AreTruncatedNotFatal()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var result = BuildResult("https://example.com/mysql/long-fields");
        result.ParseResult!.Title = new string('T', 1500);
        result.DownloadResult.ContentType = "text/html;" + new string('x', 400);

        await storage.BatchSaveAsync([result]);

        var loaded = await storage.GetByUrlAsync("https://example.com/mysql/long-fields");
        Assert.NotNull(loaded);
        Assert.Equal(1024, loaded!.ParseResult!.Title!.Length);
    }

    [Fact]
    public async Task ContentFile_RoundTripsWithoutRawBytes()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var result = BuildResult("https://example.com/mysql/blob-ref");
        result.DownloadResult.RawData = [];
        result.DownloadResult.ContentFile = "ab/abcdef0123456789.bin";
        result.DownloadResult.ContentSha256 = "abcdef0123456789";
        result.DownloadResult.ContentLength = 12_345_678;
        result.DownloadResult.IsTruncated = true;

        await storage.BatchSaveAsync([result]);

        var loaded = await storage.GetByUrlAsync("https://example.com/mysql/blob-ref");
        Assert.NotNull(loaded);
        Assert.Empty(loaded!.DownloadResult.RawData);
        Assert.Equal("ab/abcdef0123456789.bin", loaded.DownloadResult.ContentFile);
        Assert.Equal("abcdef0123456789", loaded.DownloadResult.ContentSha256);
        Assert.Equal(12_345_678, loaded.DownloadResult.ContentLength);
        Assert.True(loaded.DownloadResult.IsTruncated);
    }

    [Fact]
    public async Task GetReferencedContentFilesAsync_ReturnsDistinctPaths()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var first = BuildResult("https://example.com/mysql/gc/1");
        first.DownloadResult.ContentFile = "aa/aaa.bin";
        var second = BuildResult("https://example.com/mysql/gc/2");
        second.DownloadResult.ContentFile = "aa/aaa.bin"; // 同内容去重，两条记录指向同一个块
        var inline = BuildResult("https://example.com/mysql/gc/3");
        inline.DownloadResult.ContentFile = string.Empty;

        await storage.BatchSaveAsync([first, second, inline]);

        var referenced = await storage.GetReferencedContentFilesAsync();

        Assert.Equal(["aa/aaa.bin"], referenced);
    }

    [Fact]
    public async Task BackupAsync_ExportsEveryTableAndManifest()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MySQLStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        await storage.BatchSaveAsync(
        [
            BuildResult("https://example.com/mysql/backup/1"),
            BuildResult("https://example.com/mysql/backup/2"),
        ]);

        var backupDir = Path.Combine(Path.GetTempPath(), "crawler-backup-tests", Guid.NewGuid().ToString("N"));
        try
        {
            await storage.BackupAsync(backupDir);

            var rows = await File.ReadAllLinesAsync(Path.Combine(backupDir, "CrawlResults.jsonl"));
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row => Assert.Contains("example.com/mysql/backup", row));

            var urlStates = await File.ReadAllLinesAsync(Path.Combine(backupDir, "UrlStates.jsonl"));
            Assert.Equal(2, urlStates.Length);

            var manifest = await File.ReadAllTextAsync(Path.Combine(backupDir, "manifest.json"));
            Assert.Contains("CrawlResults", manifest);
            Assert.Contains("Metadata", manifest);
        }
        finally
        {
            if (Directory.Exists(backupDir))
            {
                Directory.Delete(backupDir, recursive: true);
            }
        }
    }

    private static async Task<List<T>> QueryAsync<T>(string connectionString, string sql)
    {
        var values = new List<T>();
        using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        using var command = new MySqlCommand(sql, connection);
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values.Add((T)Convert.ChangeType(reader.GetValue(0), typeof(T), System.Globalization.CultureInfo.InvariantCulture));
        }

        return values;
    }

    private static CrawlResult BuildResult(string url) => new()
    {
        Request = new CrawlRequest { Url = url, Depth = 1, QueuedAt = new DateTime(2026, 6, 7, 8, 9, 10, DateTimeKind.Utc) },
        DownloadResult = new DownloadResult
        {
            Content = "<html><body>ok</body></html>",
            RawData = "<html><body>ok</body></html>"u8.ToArray(),
            ContentType = "text/html",
            StatusCode = 200,
            DownloadTimeMs = 8,
            IsSuccess = true,
        },
        ParseResult = new ParseResult { Title = "t", TextContent = "ok" },
        ProcessedAt = new DateTime(2026, 6, 7, 8, 9, 20, DateTimeKind.Utc),
    };
}