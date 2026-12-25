// <copyright file="SQLiteFinalUrlTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Storage;

using System;
using System.IO;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using System.Data.SQLite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// SQLite 后端的 FinalUrl 列：新建库写读往返，旧库启动补列后历史行读为空.
/// </summary>
/// <remarks>
/// 文件存储是精简 DTO，加字段必须显式映射；SQLite 是列级映射，加字段还要改表结构。
/// 这两条比"在实体上加个属性"重得多，所以必须各有用例盯着：一条保证新库不丢值，
/// 一条保证旧库不因为缺列起不来、也不会把 NULL 读成 null 字符串。
/// </remarks>
public sealed class SQLiteFinalUrlTests : IDisposable
{
    private readonly string databasePath;

    /// <summary>
    /// Initializes a new instance of the <see cref="SQLiteFinalUrlTests"/> class.
    /// </summary>
    public SQLiteFinalUrlTests()
    {
        this.databasePath = Path.Combine(
            Path.GetTempPath(),
            "crawler-sqlite-finalurl-" + Guid.NewGuid().ToString("N") + ".db");
    }

    /// <summary>
    /// 新库：写进去的 FinalUrl 要能原样读回来，且 EffectiveUrl 取的是它.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task SaveThenRead_PreservesFinalUrl()
    {
        using var storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        await storage.InitializeAsync();

        await storage.SaveAsync(Result("https://a.test/a", "https://a.test/b/"));

        var back = await storage.GetByUrlAsync("https://a.test/a");
        Assert.NotNull(back);
        Assert.Equal("https://a.test/a", back!.DownloadResult.Url);
        Assert.Equal("https://a.test/b/", back.DownloadResult.FinalUrl);
        Assert.Equal("https://a.test/b/", back.DownloadResult.EffectiveUrl);
    }

    /// <summary>
    /// 没有重定向时 FinalUrl 落库为空，读回也是空串（不是 null，也不是 "null"）。
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task SaveThenRead_NoRedirect_EmptyFinalUrl()
    {
        using var storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        await storage.InitializeAsync();

        await storage.SaveAsync(Result("https://a.test/plain", string.Empty));

        var back = await storage.GetByUrlAsync("https://a.test/plain");
        Assert.NotNull(back);
        Assert.Equal(string.Empty, back!.DownloadResult.FinalUrl);
        Assert.Equal("https://a.test/plain", back.DownloadResult.EffectiveUrl);
    }

    /// <summary>
    /// 旧库（CrawlResults 没有 FinalUrl 列）：初始化补列成功，历史行读回空串，EffectiveUrl 退回 Url.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task LegacyTableWithoutFinalUrl_GetsColumnAdded_AndHistoricalRowReadsEmpty()
    {
        this.CreateLegacyDatabase();

        using var storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        await storage.InitializeAsync();

        var back = await storage.GetByUrlAsync("https://legacy.test/p");
        Assert.NotNull(back);
        Assert.Equal(string.Empty, back!.DownloadResult.FinalUrl);
        Assert.Equal("https://legacy.test/p", back.DownloadResult.EffectiveUrl);
    }

    /// <summary>
    /// 补列之后新写入的行仍然能存 FinalUrl（不是"补完列就忘了写"）.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task AfterLegacyMigration_NewRowsStillKeepFinalUrl()
    {
        this.CreateLegacyDatabase();

        using var storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        await storage.InitializeAsync();
        await storage.SaveAsync(Result("https://legacy.test/new", "https://legacy.test/new-final/"));

        var back = await storage.GetByUrlAsync("https://legacy.test/new");
        Assert.NotNull(back);
        Assert.Equal("https://legacy.test/new-final/", back!.DownloadResult.FinalUrl);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        SQLiteConnection.ClearAllPools();
        try
        {
            if (File.Exists(this.databasePath))
            {
                File.Delete(this.databasePath);
            }
        }
        catch
        {
            // 临时库删不掉不影响断言结论
        }
    }

    private static CrawlResult Result(string url, string finalUrl) => new()
    {
        Request = new CrawlRequest { Url = url },
        DownloadResult = new DownloadResult
        {
            Url = url,
            FinalUrl = finalUrl,
            Content = "<html><body>ok</body></html>",
            ContentType = "text/html",
            StatusCode = 200,
            IsSuccess = true,
        },
        ParseResult = new ParseResult { Title = "t", TextContent = "c" },
        ProcessedAt = DateTime.UtcNow,
    };

    /// <summary>
    /// 造一个"补列之前"的库：表结构完整，唯独没有 FinalUrl，
    /// 且已有一行历史数据（用旧版写入路径能写出的列组合）。
    /// </summary>
    private void CreateLegacyDatabase()
    {
        using var connection = new SQLiteConnection($"Data Source={this.databasePath}");
        connection.Open();

        using (var create = connection.CreateCommand())
        {
            create.CommandText = @"
                CREATE TABLE CrawlResults (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Url TEXT UNIQUE NOT NULL,
                    Content TEXT,
                    RawData BLOB,
                    ContentType TEXT,
                    StatusCode INTEGER,
                    DownloadTimeMs INTEGER,
                    ProcessedAt DATETIME DEFAULT CURRENT_TIMESTAMP,
                    Depth INTEGER DEFAULT 0,
                    Referrer TEXT,
                    Title TEXT,
                    TextContent TEXT,
                    ErrorMessage TEXT,
                    IsSuccess INTEGER DEFAULT 1,
                    ContentFile TEXT,
                    ContentSha256 TEXT,
                    ContentLength INTEGER DEFAULT 0,
                    IsTruncated INTEGER DEFAULT 0
                )";
            create.ExecuteNonQuery();
        }

        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = @"
                INSERT INTO CrawlResults (Url, Content, ContentType, StatusCode, DownloadTimeMs, Depth, IsSuccess, ContentLength, IsTruncated)
                VALUES ('https://legacy.test/p', '<html><body>old</body></html>', 'text/html', 200, 0, 0, 1, 0, 0)";
            insert.ExecuteNonQuery();
        }
    }
}
