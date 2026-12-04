using System.Data.SQLite;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// SQLiteStorage 落库行为测试。存储层此前没有任何测试，这里用真实临时数据库文件验证：
/// 1) UrlState.DiscoveredAt 取真实入队时间而不是伪造值；
/// 2) 重复保存同一 URL 不会产生重复行；
/// 3) 关联表（ExtractedData/Links/Images）在重存时被整体替换而不是累加。
/// </summary>
public sealed class SQLiteStorageTests : IAsyncLifetime
{
    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"crawler-storage-{Guid.NewGuid():N}.db");
    private SQLiteStorage storage = null!;

    public async Task InitializeAsync()
    {
        this.storage = new SQLiteStorage(this.databasePath, null);
        await this.storage.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        this.storage.Dispose();
        TryDelete(this.databasePath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task BatchSave_UsesRealQueuedAtAsDiscoveredAt()
    {
        var queuedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var result = BuildResult("https://example.com/a", queuedAt: queuedAt);

        await this.storage.BatchSaveAsync([result]);

        var discoveredAt = await ReadScalarAsync<DateTime>(
            "SELECT DiscoveredAt FROM UrlStates WHERE Url = 'https://example.com/a'");

        // System.Data.SQLite 以本地时间文本存 DATETIME，读回为 Unspecified，这里按瞬时（UTC）比较
        Assert.Equal(queuedAt, NormalizeToUtc(discoveredAt));
        // 旧实现恒定写 UtcNow-5min，这里显式证明它不再等于"当前时间减 5 分钟"
        Assert.NotEqual(DateTime.UtcNow.AddMinutes(-5).ToString("yyyyMMddHHmm"), discoveredAt.ToString("yyyyMMddHHmm"));
    }

    [Fact]
    public async Task BatchSave_FallsBackToProcessedAt_WhenQueuedAtMissing()
    {
        var processedAt = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var result = BuildResult("https://example.com/b", queuedAt: null, processedAt: processedAt);

        await this.storage.BatchSaveAsync([result]);

        var discoveredAt = await ReadScalarAsync<DateTime>(
            "SELECT DiscoveredAt FROM UrlStates WHERE Url = 'https://example.com/b'");

        Assert.Equal(processedAt, NormalizeToUtc(discoveredAt));
    }

    [Fact]
    public async Task BatchSave_SameUrlTwice_KeepsSingleRow()
    {
        await this.storage.BatchSaveAsync([BuildResult("https://example.com/c", queuedAt: DateTime.UtcNow)]);
        await this.storage.BatchSaveAsync([BuildResult("https://example.com/c", queuedAt: DateTime.UtcNow)]);

        var rows = await ReadScalarAsync<long>(
            "SELECT COUNT(*) FROM CrawlResults WHERE Url = 'https://example.com/c'");

        Assert.Equal(1L, rows);
    }

    [Fact]
    public async Task BatchSave_ReplacesChildRows_InsteadOfAccumulating()
    {
        var first = BuildResult("https://example.com/d", queuedAt: DateTime.UtcNow);
        first.ParseResult.Links = ["https://example.com/l1", "https://example.com/l2"];
        first.ParseResult.Images = ["https://example.com/i1.png"];
        first.ParseResult.ExtractedData = new Dictionary<string, object> { ["price"] = "10" };
        await this.storage.BatchSaveAsync([first]);

        var second = BuildResult("https://example.com/d", queuedAt: DateTime.UtcNow);
        second.ParseResult.Links = ["https://example.com/l3"];
        second.ParseResult.Images = ["https://example.com/i2.png"];
        second.ParseResult.ExtractedData = new Dictionary<string, object> { ["price"] = "20" };
        await this.storage.BatchSaveAsync([second]);

        Assert.Equal(1L, await ReadScalarAsync<long>("SELECT COUNT(*) FROM Links WHERE SourceUrl = 'https://example.com/d'"));
        Assert.Equal(1L, await ReadScalarAsync<long>("SELECT COUNT(*) FROM Images WHERE Url = 'https://example.com/d'"));
        Assert.Equal(1L, await ReadScalarAsync<long>("SELECT COUNT(*) FROM ExtractedData WHERE Url = 'https://example.com/d'"));
        Assert.Equal("20", await ReadScalarAsync<string>("SELECT DataValue FROM ExtractedData WHERE Url = 'https://example.com/d'"));
    }

    [Fact]
    public async Task BatchSave_EmptyList_WritesNothing()
    {
        await this.storage.BatchSaveAsync([]);

        Assert.Equal(0L, await ReadScalarAsync<long>("SELECT COUNT(*) FROM CrawlResults"));
    }

    [Fact]
    public async Task GetByUrlAsync_RoundTripsSavedResult()
    {
        await this.storage.SaveAsync(BuildResult("https://example.com/rt"));

        var loaded = await this.storage.GetByUrlAsync("https://example.com/rt");

        Assert.NotNull(loaded);
        Assert.Equal("https://example.com/rt", loaded!.Request.Url);
        Assert.Equal(200, loaded.DownloadResult.StatusCode);
    }

    [Fact]
    public async Task GetByDomainAsync_FiltersByHost()
    {
        await this.storage.BatchSaveAsync([
            BuildResult("https://a.example.com/1"),
            BuildResult("https://b.other.org/2"),
        ]);

        var results = (await this.storage.GetByDomainAsync("example.com")).ToList();

        Assert.Single(results);
        Assert.Contains("example.com", results[0].Request.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetStatisticsAsync_CountsSavedResults()
    {
        await this.storage.BatchSaveAsync([
            BuildResult("https://example.com/s1"),
            BuildResult("https://example.com/s2"),
        ]);

        var stats = await this.storage.GetStatisticsAsync();

        Assert.Equal(2L, stats.TotalUrlsProcessed);
        Assert.Equal(2L, stats.SuccessCount);
        Assert.Equal(0L, stats.ErrorCount);
    }

    [Fact]
    public async Task DeleteAsync_RemovesContentAndState()
    {
        await this.storage.SaveAsync(BuildResult("https://example.com/del"));

        var deleted = await this.storage.DeleteAsync("https://example.com/del");

        Assert.True(deleted);
        Assert.Null(await this.storage.GetByUrlAsync("https://example.com/del"));
        Assert.Equal(0L, await this.storage.GetTotalCountAsync());
    }

    private static CrawlResult BuildResult(string url, DateTime? queuedAt = null, DateTime? processedAt = null)
    {
        var processed = processedAt ?? new DateTime(2026, 1, 2, 3, 5, 0, DateTimeKind.Utc);
        return new CrawlResult
        {
            Request = new CrawlRequest { Url = url, Depth = 1, QueuedAt = queuedAt },
            DownloadResult = new DownloadResult
            {
                Content = "<html><body>ok</body></html>",
                RawData = "<html><body>ok</body></html>"u8.ToArray(),
                ContentType = "text/html",
                StatusCode = 200,
                DownloadTimeMs = 12,
                IsSuccess = true,
            },
            ParseResult = new ParseResult
            {
                Title = "t",
                TextContent = "ok",
                Links = [],
                Images = [],
                ExtractedData = new Dictionary<string, object>(),
            },
            ProcessedAt = processed,
        };
    }

    private async Task<T> ReadScalarAsync<T>(string sql)
    {
        using var connection = new SQLiteConnection($"Data Source={this.databasePath};Version=3;");
        await connection.OpenAsync();
        using var command = new SQLiteCommand(sql, connection);
        var value = await command.ExecuteScalarAsync();
        Assert.NotNull(value);
        if (typeof(T) == typeof(DateTime))
        {
            return (T)(object)Convert.ToDateTime(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static DateTime NormalizeToUtc(DateTime value)
        => value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime()
            : value.ToUniversalTime();

    private static void TryDelete(string path)
    {
        foreach (var candidate in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响断言结果
            }
        }
    }
}