// <copyright file="SqliteApiResponseIndexTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Storage;

using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// SQLite 后端的接口跨页索引（此前只有文件存储实现，换 DB 就 supported=false）.
/// </summary>
public sealed class SqliteApiResponseIndexTests : IDisposable
{
    private readonly string databasePath;

    private readonly SQLiteStorage storage;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteApiResponseIndexTests"/> class.
    /// </summary>
    public SqliteApiResponseIndexTests()
    {
        this.databasePath = Path.Combine(Path.GetTempPath(), "crawler-api-index-" + Guid.NewGuid().ToString("N") + ".db");
        this.storage = new SQLiteStorage(this.databasePath, NullLogger<SQLiteStorage>.Instance);
        this.storage.InitializeAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// 落库后能按接口地址检索，字段与写入一致.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_FindsCapturedApiByKeyword()
    {
        await this.storage.SaveAsync(Result("https://shop.test/list", "/api/items?page=1", "{\"total\":3}"));

        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync("items", null, 50));

        Assert.Equal("https://shop.test/list", hit.PageUrl);
        Assert.Equal("/api/items?page=1", hit.ApiUrl);
        Assert.Equal(200, hit.StatusCode);
        Assert.Contains("total", hit.BodySnippet, StringComparison.Ordinal);
    }

    /// <summary>
    /// 关键字命中响应体内容.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_MatchesResponseBodyContent()
    {
        await this.storage.SaveAsync(Result("https://voice.test/list", "/api/detail?id=7", "{\"name\":\"声纹比对\"}"));

        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync("声纹", null, 50));

        Assert.Equal("/api/detail?id=7", hit.ApiUrl);
    }

    /// <summary>
    /// host 过滤按页面域名.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_FiltersByPageHost()
    {
        await this.storage.SaveAsync(Result("https://a.test/x", "/api/x", "{}"));
        await this.storage.SaveAsync(Result("https://b.test/y", "/api/y", "{}"));

        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync(null, "B.TEST", 50));

        Assert.Equal("https://b.test/y", hit.PageUrl);
    }

    /// <summary>
    /// 同一页面重爬只留本次捕获，旧行要清掉.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Save_SamePageAgain_ReplacesPreviousRows()
    {
        await this.storage.SaveAsync(Result("https://shop.test/detail", "/api/item/1", "{\"v\":1}"));
        await this.storage.SaveAsync(Result("https://shop.test/detail", "/api/item/2", "{\"v\":2}"));

        var hits = await this.storage.SearchApiResponsesAsync("api/item", null, 50);

        var hit = Assert.Single(hits);
        Assert.Equal("/api/item/2", hit.ApiUrl);
    }

    /// <summary>
    /// 复杂提取值要按 JSON 入库，否则重建索引时读回来只是类型名.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Save_ComplexExtractedData_StoredAsJson()
    {
        await this.storage.SaveAsync(Result("https://shop.test/detail", "/api/item/9", "{\"name\":\"甲马版画\"}"));

        var stored = await this.storage.GetByUrlAsync("https://shop.test/detail");

        Assert.NotNull(stored);
        var raw = Assert.IsType<string>(stored!.ParseResult!.ExtractedData!["apiResponses"]);
        Assert.Contains("甲马版画", raw, StringComparison.Ordinal);
        Assert.Contains("[", raw, StringComparison.Ordinal);
    }

    /// <summary>
    /// 重建索引要能从数据库里的 apiResponses 还原条目.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Rebuild_RestoresEntriesFromDatabase()
    {
        await this.storage.SaveAsync(Result("https://farm.test/p", "/api/farm.json", "{\"title\":\"甲马版画\"}"));

        var rebuilt = await this.storage.RebuildApiIndexAsync();
        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync("甲马", null, 50));

        Assert.Equal(1, rebuilt);
        Assert.Equal("/api/farm.json", hit.ApiUrl);
        Assert.Equal("farm.test", hit.PageUrl.Replace("https://", string.Empty, StringComparison.Ordinal).Split('/')[0]);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        this.storage.Dispose();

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
                // 临时库清理失败不影响测试结论
            }
        }
    }

    private static CrawlResult Result(string pageUrl, string apiUrl, string body)
    {
        var extracted = new Dictionary<string, object>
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
        };

        return new CrawlResult
        {
            Request = new CrawlRequest { Url = pageUrl },
            ProcessedAt = DateTime.UtcNow,
            DownloadResult = new DownloadResult { Url = pageUrl, IsSuccess = true, StatusCode = 200 },
            ParseResult = new ParseResult
            {
                Url = pageUrl,
                Title = "t",
                TextContent = "body",
                ExtractedData = extracted,
                Links = new List<string>(),
            },
        };
    }
}