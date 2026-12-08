using System.Data.SQLite;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// 历史 RawData 清理测试。这块是破坏性动作，四个行为必须钉住：
/// 1) dry-run 只报数字、不改文件；
/// 2) 单轮条数上限按"最旧优先"截断，不是随机挑；
/// 3) 时间条件真的生效（不能把新记录也清掉）；
/// 4) 只清 RawData，正文与内容块引用必须还在。
/// </summary>
public sealed class RawDataCleanupTests
{
    private static readonly DateTime Old = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Middle = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Newest = new(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task FileBackend_DryRun_ReportsWithoutModifying()
    {
        var root = NewTempDirectory();
        try
        {
            var storage = new FileSystemStorage(root, null);
            await storage.BatchSaveAsync([BuildResult("https://example.com/a", Old)]);

            var result = await storage.ClearRawDataAsync(new RawDataCleanupOptions { DryRun = true });

            Assert.True(result.DryRun);
            Assert.Equal(1, result.Eligible);
            Assert.Equal(1, result.Selected);
            Assert.Equal(0, result.Cleared);
            Assert.True(result.EstimatedBytesFreed > 0);

            var loaded = await storage.GetByUrlAsync("https://example.com/a");
            Assert.NotNull(loaded);
            Assert.NotEmpty(loaded!.DownloadResult.RawData);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task FileBackend_ClearsOldestUpToMaxRecords()
    {
        var root = NewTempDirectory();
        try
        {
            var storage = new FileSystemStorage(root, null);
            await storage.BatchSaveAsync([
                BuildResult("https://example.com/oldest", Old),
                BuildResult("https://example.com/middle", Middle),
                BuildResult("https://example.com/newest", Newest),
            ]);

            var result = await storage.ClearRawDataAsync(new RawDataCleanupOptions
            {
                MaxRecords = 2,
                DryRun = false,
            });

            Assert.Equal(3, result.Eligible);
            Assert.Equal(2, result.Selected);
            Assert.Equal(2, result.Cleared);

            // 最旧的两条被清，最新的一条原样保留：证明截断方向是"从旧到新"
            Assert.Empty((await storage.GetByUrlAsync("https://example.com/oldest"))!.DownloadResult.RawData);
            Assert.Empty((await storage.GetByUrlAsync("https://example.com/middle"))!.DownloadResult.RawData);
            Assert.NotEmpty((await storage.GetByUrlAsync("https://example.com/newest"))!.DownloadResult.RawData);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task FileBackend_RespectsCutoff()
    {
        var root = NewTempDirectory();
        try
        {
            var storage = new FileSystemStorage(root, null);
            await storage.BatchSaveAsync([
                BuildResult("https://example.com/ancient", DateTime.UtcNow.AddDays(-60)),
                BuildResult("https://example.com/fresh", DateTime.UtcNow.AddDays(-1)),
            ]);

            var result = await storage.ClearRawDataAsync(new RawDataCleanupOptions
            {
                CutoffUtc = DateTime.UtcNow.AddDays(-30),
                DryRun = false,
            });

            Assert.Equal(1, result.Eligible);
            Assert.Equal(1, result.Cleared);
            Assert.Empty((await storage.GetByUrlAsync("https://example.com/ancient"))!.DownloadResult.RawData);
            Assert.NotEmpty((await storage.GetByUrlAsync("https://example.com/fresh"))!.DownloadResult.RawData);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task FileBackend_KeepsHtmlAndBlobReference()
    {
        var root = NewTempDirectory();
        try
        {
            var storage = new FileSystemStorage(root, null);
            var result = BuildResult("https://example.com/blob", Old);
            result.DownloadResult.ContentFile = "ab/abcdef.html";
            result.DownloadResult.ContentSha256 = "deadbeef";
            await storage.SaveAsync(result);

            await storage.ClearRawDataAsync(new RawDataCleanupOptions { DryRun = false });

            var loaded = await storage.GetByUrlAsync("https://example.com/blob");
            Assert.NotNull(loaded);
            Assert.Equal("<html><body>ok</body></html>", loaded!.DownloadResult.Content);
            Assert.Equal("ab/abcdef.html", loaded.DownloadResult.ContentFile);
            Assert.Equal("deadbeef", loaded.DownloadResult.ContentSha256);
            Assert.Equal("t", loaded.ParseResult?.Title);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task SqliteBackend_DryRun_ReportsWithoutModifying()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"crawler-rawdata-{Guid.NewGuid():N}.db");
        var storage = new SQLiteStorage(databasePath, null);
        await storage.InitializeAsync();
        try
        {
            await storage.BatchSaveAsync([BuildResult("https://example.com/a", Old)]);

            var result = await storage.ClearRawDataAsync(new RawDataCleanupOptions { DryRun = true });

            Assert.Equal(1, result.Eligible);
            Assert.Equal(1, result.Selected);
            Assert.Equal(0, result.Cleared);
            Assert.NotNull(await ReadRawDataAsync(databasePath, "https://example.com/a"));
        }
        finally
        {
            storage.Dispose();
            TryDelete(databasePath);
        }
    }

    [Fact]
    public async Task SqliteBackend_ClearsOldestAndKeepsContent()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"crawler-rawdata-{Guid.NewGuid():N}.db");
        var storage = new SQLiteStorage(databasePath, null);
        await storage.InitializeAsync();
        try
        {
            await storage.BatchSaveAsync([
                BuildResult("https://example.com/oldest", Old),
                BuildResult("https://example.com/middle", Middle),
                BuildResult("https://example.com/newest", Newest),
            ]);

            var result = await storage.ClearRawDataAsync(new RawDataCleanupOptions
            {
                MaxRecords = 2,
                DryRun = false,
            });

            Assert.Equal(3, result.Eligible);
            Assert.Equal(2, result.Cleared);

            Assert.Null(await ReadRawDataAsync(databasePath, "https://example.com/oldest"));
            Assert.Null(await ReadRawDataAsync(databasePath, "https://example.com/middle"));
            Assert.NotNull(await ReadRawDataAsync(databasePath, "https://example.com/newest"));

            // 正文不能被顺手删掉：这两列在同一张表上，最容易写错的就是把 Content 一起置空
            Assert.Equal("<html><body>ok</body></html>", await ReadScalarAsync<string>(databasePath, "Content", "https://example.com/oldest"));

            // 记录本身还在，只是少了原始字节
            Assert.Equal(3L, await storage.GetTotalCountAsync());
        }
        finally
        {
            storage.Dispose();
            TryDelete(databasePath);
        }
    }

    [Fact]
    public async Task FileBackend_ScannedCountsRecordsWithoutRawData()
    {
        // Scanned 的口径是"扫过多少条记录"，不是"有多少条带 RawData"。
        // 差值必须能把"没有原始字节"和"已经清干净"区分开，否则看板读不出真实状态。
        var root = NewTempDirectory();
        try
        {
            var storage = new FileSystemStorage(root, null);
            var withoutRawData = BuildResult("https://example.com/no-raw", Old);
            withoutRawData.DownloadResult.RawData = null;
            await storage.SaveAsync(BuildResult("https://example.com/with-raw", Old));
            await storage.SaveAsync(withoutRawData);

            var result = await storage.ClearRawDataAsync(new RawDataCleanupOptions { DryRun = true });

            Assert.Equal(2, result.Scanned);
            Assert.Equal(1, result.Eligible);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task SqliteBackend_ScannedCountsRowsWithoutRawData()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"crawler-rawdata-{Guid.NewGuid():N}.db");
        var storage = new SQLiteStorage(databasePath, null);
        await storage.InitializeAsync();
        try
        {
            var withoutRawData = BuildResult("https://example.com/no-raw", Old);
            withoutRawData.DownloadResult.RawData = null;
            await storage.SaveAsync(BuildResult("https://example.com/with-raw", Old));
            await storage.SaveAsync(withoutRawData);

            var result = await storage.ClearRawDataAsync(new RawDataCleanupOptions { DryRun = true });

            Assert.Equal(2, result.Scanned);
            Assert.Equal(1, result.Eligible);
        }
        finally
        {
            storage.Dispose();
            TryDelete(databasePath);
        }
    }

    private static byte[]? ReadRawDataSync(string databasePath, string url)
    {
        using var connection = new SQLiteConnection($"Data Source={databasePath};Version=3;");
        connection.Open();
        using var command = new SQLiteCommand("SELECT RawData FROM CrawlResults WHERE Url = @Url", connection);
        command.Parameters.AddWithValue("@Url", url);
        var value = command.ExecuteScalar();
        return value == null || value == DBNull.Value ? null : (byte[])value;
    }

    private static Task<byte[]?> ReadRawDataAsync(string databasePath, string url)
    {
        return Task.FromResult(ReadRawDataSync(databasePath, url));
    }

    private static Task<T?> ReadScalarAsync<T>(string databasePath, string column, string url)
    {
        using var connection = new SQLiteConnection($"Data Source={databasePath};Version=3;");
        connection.Open();
        using var command = new SQLiteCommand($"SELECT {column} FROM CrawlResults WHERE Url = @Url", connection);
        command.Parameters.AddWithValue("@Url", url);
        var value = command.ExecuteScalar();
        return Task.FromResult(value == null || value == DBNull.Value ? default : (T)value);
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"crawler-rawdata-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 临时文件清理失败不影响断言
        }
    }

    private static CrawlResult BuildResult(string url, DateTime processedAt) => new()
    {
        Request = new CrawlRequest { Url = url, Depth = 0 },
        DownloadResult = new DownloadResult
        {
            Content = "<html><body>ok</body></html>",
            RawData = "<html><body>ok</body></html>"u8.ToArray(),
            ContentType = "text/html",
            StatusCode = 200,
            DownloadTimeMs = 5,
            IsSuccess = true,
        },
        ParseResult = new ParseResult { Title = "t", TextContent = "ok" },
        ProcessedAt = processedAt,
    };
}