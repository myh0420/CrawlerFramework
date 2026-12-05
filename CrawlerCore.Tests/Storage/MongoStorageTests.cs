using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// MongoDBStorage 集成测试。需要一个真实 MongoDB，通过环境变量 CRAWLER_MONGO_URL 提供连接串
/// （形如 mongodb://127.0.0.1:27017/crawler_it_test，库名会被 MongoDBStorage 采用，用来和业务库隔离）。
/// 未设置时用例直接跳过，和 MySQLStorageTests 的做法保持一致。
/// 覆盖：集合与索引的建立、写入/读取/统计/删除、同一 URL 重复写入只留一条，
/// 以及"主记录 upsert 后按先删后插重建子集合"这一顺序修复（子集合不能残留上一轮数据，也不能被删空）。
/// </summary>
public sealed class MongoStorageTests
{
    private static string? ConnectionString => Environment.GetEnvironmentVariable("CRAWLER_MONGO_URL");

    [Fact]
    public async Task Initialize_CreatesAllCollections()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();

        var database = OpenDatabase(connectionString);
        var names = await (await database.ListCollectionNamesAsync()).ToListAsync();

        foreach (var expected in new[] { "crawlResults", "crawlStates", "urlStates", "extractedData", "links", "images" })
        {
            Assert.Contains(expected, names);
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

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var url = "https://example.com/mongo/1";
        await storage.SaveAsync(BuildResult(url));

        var loaded = await storage.GetByUrlAsync(url);
        Assert.NotNull(loaded);
        Assert.Equal(200, loaded!.DownloadResult.StatusCode);
        Assert.Equal("t", loaded.ParseResult!.Title);

        Assert.Equal(1L, await storage.GetTotalCountAsync());

        var stats = await storage.GetStatisticsAsync();
        Assert.Equal(1, stats.TotalUrlsProcessed);
        Assert.Equal(1, stats.SuccessCount);
        Assert.Equal(0, stats.ErrorCount);

        // 子集合应跟着主记录一起落库
        var database = OpenDatabase(connectionString);
        Assert.Equal(2, await CountAsync(database, "links", "sourceUrl", url));
        Assert.Equal(1, await CountAsync(database, "images", "url", url));
        Assert.Equal(1, await CountAsync(database, "extractedData", "url", url));

        // UrlState / CrawlState 的 Url / JobId 被映射成 _id，文档里没有同名字段，只能按 _id 数
        Assert.Equal(1, await CountAsync(database, "urlStates", "_id", url));

        Assert.True(await storage.DeleteAsync(url));
        Assert.Equal(0L, await storage.GetTotalCountAsync());
        Assert.Equal(0, await CountAsync(database, "links", "sourceUrl", url));
        Assert.Equal(0, await CountAsync(database, "urlStates", "_id", url));
    }

    [Fact]
    public async Task SaveTwice_SameUrl_KeepsOneDocument()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var url = "https://example.com/mongo/dup";
        await storage.BatchSaveAsync([BuildResult(url)]);
        await storage.BatchSaveAsync([BuildResult(url)]);

        Assert.Equal(1L, await storage.GetTotalCountAsync());
    }

    /// <summary>
    /// 回归用例：DeleteMany 与 InsertMany 曾经跑在同一个 Task.WhenAll 里，
    /// 删除可能在插入之后落地，把刚写进去的链接/图片/提取数据删掉。
    /// 这里连续多轮写同一个 URL，每轮内容条数都不一样，最后一轮必须完整保留、且不能有上一轮的残留。
    /// </summary>
    [Fact]
    public async Task BatchSave_RepeatedWrites_KeepsLatestChildrenOnly()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var url = "https://example.com/mongo/rewrite";
        var database = OpenDatabase(connectionString);

        for (var round = 0; round < 12; round++)
        {
            var result = BuildResult(url);
            result.ParseResult!.Links = Enumerable.Range(0, 3)
                .Select(i => $"https://example.com/mongo/rewrite/{round}/{i}")
                .ToList();
            result.ParseResult.Images =
            [
                $"https://example.com/mongo/rewrite/{round}.png",
                $"https://example.com/mongo/rewrite/{round}-thumb.png",
            ];
            result.ParseResult.ExtractedData = new Dictionary<string, object> { ["round"] = round };

            await storage.SaveAsync(result);

            Assert.Equal(1L, await storage.GetTotalCountAsync());
            Assert.Equal(3, await CountAsync(database, "links", "sourceUrl", url));
            Assert.Equal(2, await CountAsync(database, "images", "url", url));
            Assert.Equal(1, await CountAsync(database, "extractedData", "url", url));
        }
    }

    [Fact]
    public async Task CrawlState_And_UrlState_RoundTrip()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        await storage.SaveCrawlStateAsync(new CrawlState
        {
            JobId = "job-mongo-it",
            StartTime = new DateTime(2026, 6, 7, 8, 0, 0, DateTimeKind.Utc),
            Status = CrawlerStatus.Running,
            TotalUrlsProcessed = 7,
        });

        var state = await storage.GetCrawlStateAsync("job-mongo-it");
        Assert.NotNull(state);
        Assert.Equal(7, state!.TotalUrlsProcessed);
        Assert.Equal(CrawlerStatus.Running, state.Status);

        await storage.SaveUrlStateAsync(new UrlState
        {
            Url = "https://example.com/mongo/state",
            DiscoveredAt = new DateTime(2026, 6, 7, 8, 0, 0, DateTimeKind.Utc),
            ProcessedAt = new DateTime(2026, 6, 7, 8, 0, 5, DateTimeKind.Utc),
            StatusCode = 204,
        });

        var urlState = await storage.GetUrlStateAsync("https://example.com/mongo/state");
        Assert.NotNull(urlState);
        Assert.Equal(204, urlState!.StatusCode);
    }

    [Fact]
    public async Task GetByDomain_UsesRegexAndLimit()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        await storage.BatchSaveAsync(
        [
            BuildResult("https://example.com/mongo/domain/1"),
            BuildResult("https://example.com/mongo/domain/2"),
            BuildResult("https://other.test/mongo/domain/3"),
        ]);

        var matched = (await storage.GetByDomainAsync("example.com")).ToList();
        Assert.Equal(2, matched.Count);

        var limited = (await storage.GetByDomainAsync("example.com", 1)).ToList();
        Assert.Single(limited);
    }

    [Fact]
    public async Task ContentFile_RoundTripsWithoutRawBytes()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var url = "https://example.com/mongo/blob-ref";
        var result = BuildResult(url);
        result.DownloadResult.RawData = [];
        result.DownloadResult.ContentFile = "cd/0123456789abcdef.mp4";
        result.DownloadResult.ContentSha256 = "0123456789abcdef";
        result.DownloadResult.ContentLength = 9_000_000;
        result.DownloadResult.IsTruncated = false;

        await storage.SaveAsync(result);

        var loaded = await storage.GetByUrlAsync(url);
        Assert.NotNull(loaded);
        Assert.Empty(loaded!.DownloadResult.RawData);
        Assert.Equal("cd/0123456789abcdef.mp4", loaded.DownloadResult.ContentFile);
        Assert.Equal(9_000_000, loaded.DownloadResult.ContentLength);

        // 落盘后单条文档不再背着原始字节：整条文档应该很小，不会再顶到 16MB 上限
        var database = OpenDatabase(connectionString);
        var document = await database.GetCollection<BsonDocument>("crawlResults").Find(new BsonDocument("request.url", url)).FirstAsync();
        Assert.True(document.ToBson().Length < 64 * 1024, $"文档仍有 {document.ToBson().Length} 字节");
    }

    [Fact]
    public async Task GetReferencedContentFilesAsync_ReturnsDistinctPaths()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        var first = BuildResult("https://example.com/mongo/gc/1");
        first.DownloadResult.ContentFile = "bb/bbb.bin";
        var second = BuildResult("https://example.com/mongo/gc/2");
        second.DownloadResult.ContentFile = "bb/bbb.bin";
        var inline = BuildResult("https://example.com/mongo/gc/3");
        inline.DownloadResult.ContentFile = string.Empty;

        await storage.BatchSaveAsync([first, second, inline]);

        var referenced = await storage.GetReferencedContentFilesAsync();

        Assert.Equal(["bb/bbb.bin"], referenced);
    }

    [Fact]
    public async Task BackupAsync_ExportsJsonlAndManifest()
    {
        var connectionString = ConnectionString;
        if (string.IsNullOrEmpty(connectionString))
        {
            return;
        }

        using var storage = new MongoDBStorage(connectionString, null);
        await storage.InitializeAsync();
        await storage.ClearAllAsync();

        await storage.BatchSaveAsync(
        [
            BuildResult("https://example.com/mongo/backup/1"),
            BuildResult("https://example.com/mongo/backup/2"),
        ]);

        var backupDir = Path.Combine(Path.GetTempPath(), "crawler-backup-tests", Guid.NewGuid().ToString("N"));
        try
        {
            await storage.BackupAsync(backupDir);

            var results = await File.ReadAllLinesAsync(Path.Combine(backupDir, "crawlResults.jsonl"));
            Assert.Equal(2, results.Length);
            Assert.All(results, line => Assert.Contains("example.com/mongo/backup", line));

            var links = await File.ReadAllLinesAsync(Path.Combine(backupDir, "links.jsonl"));
            Assert.Equal(4, links.Length);

            var manifest = await File.ReadAllTextAsync(Path.Combine(backupDir, "manifest.json"));
            Assert.Contains("crawlResults", manifest);
            Assert.True(File.Exists(Path.Combine(backupDir, "manifest.json")));
        }
        finally
        {
            if (Directory.Exists(backupDir))
            {
                Directory.Delete(backupDir, recursive: true);
            }
        }
    }

    private static IMongoDatabase OpenDatabase(string connectionString)
    {
        var url = MongoUrl.Create(connectionString);
        var client = new MongoClient(url);
        return client.GetDatabase(string.IsNullOrWhiteSpace(url.DatabaseName) ? "crawler" : url.DatabaseName);
    }

    private static async Task<long> CountAsync(IMongoDatabase database, string collection, string field, string value)
    {
        var filter = Builders<BsonDocument>.Filter.Eq(field, value);
        return await database.GetCollection<BsonDocument>(collection).CountDocumentsAsync(filter);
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
        ParseResult = new ParseResult
        {
            Title = "t",
            TextContent = "ok",
            Links = ["https://example.com/a", "https://example.com/b"],
            Images = ["https://example.com/a.png"],
            ExtractedData = new Dictionary<string, object> { ["k"] = "v" },
        },
        ProcessedAt = new DateTime(2026, 6, 7, 8, 9, 20, DateTimeKind.Utc),
    };
}