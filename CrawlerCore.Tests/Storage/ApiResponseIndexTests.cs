// <copyright file="ApiResponseIndexTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Storage;

using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

/// <summary>
/// 后台接口跨页索引（对标 Scrapling 的 record_requests / network.search）.
/// </summary>
public sealed class ApiResponseIndexTests : IDisposable
{
    private readonly string tempDir;

    private readonly FileSystemStorage storage;

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiResponseIndexTests"/> class.
    /// </summary>
    public ApiResponseIndexTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), "crawler-api-index-" + Guid.NewGuid().ToString("N"));
        this.storage = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
    }

    /// <summary>
    /// 一个页面抓到的接口要能跨页检索到，且带页面地址与状态码.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_FindsCapturedApiByKeyword()
    {
        await this.storage.SaveAsync(Result("https://shop.test/list", "/api/items?page=1", 200, 512));

        var hits = await this.storage.SearchApiResponsesAsync("items", null, 50);

        var hit = Assert.Single(hits);
        Assert.Equal("https://shop.test/list", hit.PageUrl);
        Assert.Equal("/api/items?page=1", hit.ApiUrl);
        Assert.Equal(200, hit.StatusCode);
        Assert.Equal(512, hit.OriginalLength);
    }

    /// <summary>
    /// 同一接口出现在多个页面时，索引里应当有多条（这正是逐页读 ExtractedData 做不到的）.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_SameApiAcrossPages_ReturnsEveryPage()
    {
        await this.storage.SaveAsync(Result("https://shop.test/list?p=1", "/api/items", 200, 100));
        await this.storage.SaveAsync(Result("https://shop.test/list?p=2", "/api/items", 200, 200));

        var hits = await this.storage.SearchApiResponsesAsync("/api/items", null, 50);

        Assert.Equal(2, hits.Count);
        Assert.Contains(hits, h => h.PageUrl.EndsWith("p=1", StringComparison.Ordinal));
        Assert.Contains(hits, h => h.PageUrl.EndsWith("p=2", StringComparison.Ordinal));
    }

    /// <summary>
    /// 同一页面重复抓到同一接口只保留最新一条，不因为重爬把索引撑大一倍.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_SamePageAndApi_KeepsLatestOnly()
    {
        await this.storage.SaveAsync(Result("https://shop.test/detail", "/api/item/9", 200, 100));
        await this.storage.SaveAsync(Result("https://shop.test/detail", "/api/item/9", 200, 900));

        var hits = await this.storage.SearchApiResponsesAsync(null, null, 50);

        var hit = Assert.Single(hits);
        Assert.Equal(900, hit.OriginalLength);
    }

    /// <summary>
    /// host 过滤只保留该页面域名下的记录.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_FiltersByPageHost()
    {
        await this.storage.SaveAsync(Result("https://a.test/x", "/api/x", 200, 10));
        await this.storage.SaveAsync(Result("https://b.test/y", "/api/y", 200, 10));

        var hits = await this.storage.SearchApiResponsesAsync(null, "b.test", 50);

        var hit = Assert.Single(hits);
        Assert.Equal("https://b.test/y", hit.PageUrl);
    }

    /// <summary>
    /// 解析结果经过 JSON 往返后 apiResponses 变成 JArray，索引也要能识别.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_WhenApiResponsesIsJArray_StillIndexed()
    {
        var result = Result("https://j.test/p", "/api/j", 200, 42);
        result.ParseResult!.ExtractedData!["apiResponses"] = JArray.FromObject(result.ParseResult.ExtractedData["apiResponses"]);

        await this.storage.SaveAsync(result);

        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync("api/j", null, 50));
        Assert.Equal(42, hit.OriginalLength);
    }

    /// <summary>
    /// 解析器实际写入的是 List&lt;Dictionary&gt;（小写键），这种形状也必须能进索引.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_WhenApiResponsesIsParserDictionaryList_StillIndexed()
    {
        var result = Result("https://dict.test/p", null, 200, 0);
        result.ParseResult!.ExtractedData!["apiResponses"] = new List<Dictionary<string, object>>
        {
            new()
            {
                ["url"] = "/api/dict.json",
                ["status"] = 200,
                ["contentType"] = "application/json",
                ["originalLength"] = 321,
                ["truncated"] = false,
                ["body"] = "{}",
            },
        };

        await this.storage.SaveAsync(result);

        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync("dict.json", null, 50));
        Assert.Equal("https://dict.test/p", hit.PageUrl);
        Assert.Equal(321, hit.OriginalLength);
        Assert.Equal("application/json", hit.ContentType);
    }

    /// <summary>
    /// 没有捕获接口的页面不产生索引条目.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_WhenNoCapturedApi_ReturnsEmpty()
    {
        var result = Result("https://plain.test/a", null, 200, 0);
        await this.storage.SaveAsync(result);

        Assert.Empty(await this.storage.SearchApiResponsesAsync(null, null, 50));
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
    }

    private static CrawlResult Result(string pageUrl, string? apiUrl, int statusCode, int length)
    {
        var extracted = new Dictionary<string, object>();

        if (apiUrl != null)
        {
            extracted["apiResponses"] = new List<CapturedApiResponse>
            {
                new CapturedApiResponse
                {
                    Url = apiUrl,
                    StatusCode = statusCode,
                    ContentType = "application/json",
                    Body = "{}",
                    OriginalLength = length,
                    IsTruncated = false,
                },
            };
        }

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