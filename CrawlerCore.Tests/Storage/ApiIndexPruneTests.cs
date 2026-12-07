// <copyright file="ApiIndexPruneTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Storage;

using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 接口索引的保留策略：按时间淘汰、按条数留最新、dryRun 不落盘.
/// </summary>
public sealed class ApiIndexPruneTests : IDisposable
{
    private readonly string tempDir;

    private readonly string databasePath;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiIndexPruneTests"/> class.
    /// </summary>
    public ApiIndexPruneTests()
    {
        var id = Guid.NewGuid().ToString("N");
        this.tempDir = Path.Combine(Path.GetTempPath(), "crawler-index-prune-" + id);
        this.databasePath = Path.Combine(Path.GetTempPath(), "crawler-index-prune-" + id + ".db");
    }

    /// <summary>
    /// 文件后端：超过保留期的条目要被删掉，新的留下.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task FileSystem_Prune_RemovesExpiredEntries()
    {
        var storage = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        await storage.SaveAsync(Result("https://a.test/old", "/api/old", DateTime.UtcNow.AddDays(-40)));
        await storage.SaveAsync(Result("https://a.test/new", "/api/new", DateTime.UtcNow.AddDays(-1)));
        var index = (CrawlerFramework.CrawlerInterFaces.Interfaces.IApiResponseIndex)storage;

        var removed = await index.PruneApiIndexAsync(new ApiIndexPruneOptions { CutoffUtc = DateTime.UtcNow.AddDays(-30) });

        Assert.Equal(1, removed);
        var left = await index.SearchApiResponsesAsync(null, null, 50);
        Assert.Equal("/api/new", Assert.Single(left).ApiUrl);
    }

    /// <summary>
    /// 文件后端：条数上限只保留最新的 N 条.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task FileSystem_Prune_KeepsOnlyNewestByLimit()
    {
        var storage = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        await storage.SaveAsync(Result("https://a.test/1", "/api/1", DateTime.UtcNow.AddDays(-3)));
        await storage.SaveAsync(Result("https://a.test/2", "/api/2", DateTime.UtcNow.AddDays(-2)));
        await storage.SaveAsync(Result("https://a.test/3", "/api/3", DateTime.UtcNow.AddDays(-1)));
        var index = (CrawlerFramework.CrawlerInterFaces.Interfaces.IApiResponseIndex)storage;

        var removed = await index.PruneApiIndexAsync(new ApiIndexPruneOptions
        {
            CutoffUtc = DateTime.UtcNow.AddDays(-30),
            MaxEntries = 2,
        });

        Assert.Equal(1, removed);
        var left = await index.SearchApiResponsesAsync(null, null, 50);
        Assert.Equal(2, left.Count);
        Assert.DoesNotContain(left, e => e.ApiUrl == "/api/1");
    }

    /// <summary>
    /// 文件后端：dryRun 只报预计条数，不能真删.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task FileSystem_Prune_DryRunKeepsEntries()
    {
        var storage = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        await storage.SaveAsync(Result("https://a.test/old", "/api/old", DateTime.UtcNow.AddDays(-40)));
        var index = (CrawlerFramework.CrawlerInterFaces.Interfaces.IApiResponseIndex)storage;

        var removed = await index.PruneApiIndexAsync(new ApiIndexPruneOptions
        {
            CutoffUtc = DateTime.UtcNow.AddDays(-30),
            DryRun = true,
        });

        Assert.Equal(1, removed);
        Assert.Single(await index.SearchApiResponsesAsync(null, null, 50));
    }

    /// <summary>
    /// SQLite 后端：按时间删除，重开连接后不再出现.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task SQLite_Prune_RemovesExpiredEntries()
    {
        using var storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        await storage.InitializeAsync();
        await storage.SaveAsync(Result("https://a.test/old", "/api/old", DateTime.UtcNow.AddDays(-40)));
        await storage.SaveAsync(Result("https://a.test/new", "/api/new", DateTime.UtcNow.AddDays(-1)));

        var removed = await storage.PruneApiIndexAsync(new ApiIndexPruneOptions { CutoffUtc = DateTime.UtcNow.AddDays(-30) });

        Assert.Equal(1, removed);
        var left = await storage.SearchApiResponsesAsync(null, null, 50);
        Assert.Equal("/api/new", Assert.Single(left).ApiUrl);
    }

    /// <summary>
    /// SQLite 后端：条数上限生效，且 dryRun 不改数据.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task SQLite_Prune_LimitAndDryRun()
    {
        using var storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        await storage.InitializeAsync();
        await storage.SaveAsync(Result("https://a.test/1", "/api/1", DateTime.UtcNow.AddDays(-3)));
        await storage.SaveAsync(Result("https://a.test/2", "/api/2", DateTime.UtcNow.AddDays(-2)));
        await storage.SaveAsync(Result("https://a.test/3", "/api/3", DateTime.UtcNow.AddDays(-1)));

        var options = new ApiIndexPruneOptions { CutoffUtc = DateTime.UtcNow.AddDays(-30), MaxEntries = 2 };

        options.DryRun = true;
        Assert.Equal(1, await storage.PruneApiIndexAsync(options));
        Assert.Equal(3, (await storage.SearchApiResponsesAsync(null, null, 50)).Count);

        options.DryRun = false;
        Assert.Equal(1, await storage.PruneApiIndexAsync(options));
        var left = await storage.SearchApiResponsesAsync(null, null, 50);
        Assert.Equal(2, left.Count);
        Assert.DoesNotContain(left, e => e.ApiUrl == "/api/1");
    }

    /// <summary>
    /// 文件后端：带保留策略的重建不会把过期条目恢复回来.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task FileSystem_Rebuild_AppliesRetention()
    {
        var storage = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        await storage.SaveAsync(Result("https://a.test/old", "/api/old", DateTime.UtcNow.AddDays(-40)));
        await storage.SaveAsync(Result("https://a.test/new", "/api/new", DateTime.UtcNow.AddDays(-1)));
        var index = (CrawlerFramework.CrawlerInterFaces.Interfaces.IApiResponseIndex)storage;

        await index.PruneApiIndexAsync(new ApiIndexPruneOptions { CutoffUtc = DateTime.UtcNow.AddDays(-30) });
        Assert.Single(await index.SearchApiResponsesAsync(null, null, 50));

        // 不带保留策略的重建会把旧条目恢复，这正是要修的坑
        Assert.Equal(2, await index.RebuildApiIndexAsync());

        // 带上保留策略后只留下未过期的
        var rebuilt = await index.RebuildApiIndexAsync(new ApiIndexPruneOptions { CutoffUtc = DateTime.UtcNow.AddDays(-30) });

        Assert.Equal(1, rebuilt);
        var left = await index.SearchApiResponsesAsync(null, null, 50);
        Assert.Equal("/api/new", Assert.Single(left).ApiUrl);
    }

    /// <summary>
    /// 文件后端：带保留策略的重建在 dryRun 下只报条数，不改索引.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task FileSystem_Rebuild_DryRunKeepsIndex()
    {
        var storage = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        await storage.SaveAsync(Result("https://a.test/1", "/api/1", DateTime.UtcNow.AddDays(-3)));
        await storage.SaveAsync(Result("https://a.test/2", "/api/2", DateTime.UtcNow.AddDays(-2)));
        await storage.SaveAsync(Result("https://a.test/3", "/api/3", DateTime.UtcNow.AddDays(-1)));
        var index = (CrawlerFramework.CrawlerInterFaces.Interfaces.IApiResponseIndex)storage;

        var wouldWrite = await index.RebuildApiIndexAsync(new ApiIndexPruneOptions
        {
            CutoffUtc = DateTime.UtcNow.AddDays(-30),
            MaxEntries = 2,
            DryRun = true,
        });

        Assert.Equal(2, wouldWrite);
        Assert.Equal(3, (await index.SearchApiResponsesAsync(null, null, 50)).Count);
    }

    /// <summary>
    /// SQLite 后端：带保留策略的重建同样生效，且 dryRun 不动表.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task SQLite_Rebuild_AppliesRetention()
    {
        using var storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        await storage.InitializeAsync();
        await storage.SaveAsync(Result("https://a.test/old", "/api/old", DateTime.UtcNow.AddDays(-40)));
        await storage.SaveAsync(Result("https://a.test/new", "/api/new", DateTime.UtcNow.AddDays(-1)));

        await storage.PruneApiIndexAsync(new ApiIndexPruneOptions { CutoffUtc = DateTime.UtcNow.AddDays(-30) });

        var options = new ApiIndexPruneOptions { CutoffUtc = DateTime.UtcNow.AddDays(-30), DryRun = true };
        Assert.Equal(1, await storage.RebuildApiIndexAsync(options));
        Assert.Single(await storage.SearchApiResponsesAsync(null, null, 50));

        options.DryRun = false;
        Assert.Equal(1, await storage.RebuildApiIndexAsync(options));
        var left = await storage.SearchApiResponsesAsync(null, null, 50);
        Assert.Equal("/api/new", Assert.Single(left).ApiUrl);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.tempDir))
            {
                Directory.Delete(this.tempDir, true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }

        foreach (var file in new[] { this.databasePath, this.databasePath + "-journal", this.databasePath + "-wal" })
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // 同上
            }
        }
    }

    private static CrawlResult Result(string pageUrl, string apiUrl, DateTime processedAt)
    {
        var body = "{\"id\":1,\"text\":\"声纹\"}";

        return new CrawlResult
        {
            Request = new CrawlRequest { Url = pageUrl },
            ProcessedAt = processedAt,
            DownloadResult = new DownloadResult { Url = pageUrl, IsSuccess = true, StatusCode = 200 },
            ParseResult = new ParseResult
            {
                Url = pageUrl,
                Title = "t",
                TextContent = "body",
                Links = new List<string>(),
                ExtractedData = new Dictionary<string, object>
                {
                    ["apiResponses"] = new List<CapturedApiResponse>
                    {
                        new CapturedApiResponse
                        {
                            Url = apiUrl,
                            StatusCode = 200,
                            ContentType = "application/json",
                            Body = body,
                            OriginalLength = body.Length,
                            IsTruncated = false,
                        },
                    },
                },
            },
        };
    }
}