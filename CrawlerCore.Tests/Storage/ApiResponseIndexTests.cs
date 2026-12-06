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

    /// <summary>
    /// 关键字命中响应体内容，而不只是接口地址.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_MatchesResponseBodyContent()
    {
        var body = "{\"name\":\"声纹比对\",\"score\":97}";
        await this.storage.SaveAsync(Result("https://voice.test/list", "/api/detail?id=7", 200, body.Length, body));

        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync("声纹", null, 50));

        Assert.Equal("/api/detail?id=7", hit.ApiUrl);
        Assert.Contains("声纹比对", hit.BodySnippet, StringComparison.Ordinal);
    }

    /// <summary>
    /// 摘要要压成一行并限长，否则索引文件会被格式化过的 JSON 撑爆.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Snippet_CollapsesWhitespaceAndCapsLength()
    {
        var body = "{\n    \"a\": \"" + new string('x', 800) + "\",\n\t\"b\": 1\n}";
        await this.storage.SaveAsync(Result("https://long.test/p", "/api/long", 200, body.Length, body));

        var hit = Assert.Single(await this.storage.SearchApiResponsesAsync("api/long", null, 50));

        Assert.True(hit.BodySnippet.Length <= 240, $"fragment 长度 ${hit.BodySnippet.Length}");
        Assert.DoesNotContain('\n', hit.BodySnippet);
        Assert.DoesNotContain('\t', hit.BodySnippet);
        Assert.DoesNotContain("  ", hit.BodySnippet);
    }

    /// <summary>
    /// 旧版本写下的索引行没有 BodySnippet，按地址检索仍要能用（不能因为缺字段整行读不出来）.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Search_LegacyLineWithoutSnippet_StillMatchesUrl()
    {
        var metadataDir = Path.Combine(this.tempDir, "metadata");
        Directory.CreateDirectory(metadataDir);
        var legacyLine = "{\"PageUrl\":\"https://legacy.test/p\",\"ApiUrl\":\"/api/legacy.json\",\"StatusCode\":200,\"ContentType\":\"application/json\",\"OriginalLength\":10,\"IsTruncated\":false,\"CapturedAt\":\"2026-01-01T00:00:00Z\"}";
        await File.WriteAllTextAsync(Path.Combine(metadataDir, "api_index.jsonl"), legacyLine + Environment.NewLine);

        var reopened = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        var hit = Assert.Single(await reopened.SearchApiResponsesAsync("legacy.json", null, 50));

        Assert.Equal("https://legacy.test/p", hit.PageUrl);
        Assert.Equal(string.Empty, hit.BodySnippet);
    }

    /// <summary>
    /// 重建索引要能从 content 文件回填摘要，让历史数据也能按内容检索.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Rebuild_BackfillsSnippetFromContentFiles()
    {
        var body = "{\"title\":\"甲马版画\",\"count\":3}";
        await this.storage.SaveAsync(Result("https://farm.test/p", "/api/farm.json", 200, body.Length, body));

        // 模拟升级前只有地址可查：删掉索引文件，再用新实例重建
        File.Delete(Path.Combine(this.tempDir, "metadata", "api_index.jsonl"));
        var reopened = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);

        var rebuilt = await reopened.RebuildApiIndexAsync();
        var hit = Assert.Single(await reopened.SearchApiResponsesAsync("甲马", null, 50));

        Assert.Equal(1, rebuilt);
        Assert.Equal("/api/farm.json", hit.ApiUrl);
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

    private static CrawlResult Result(string pageUrl, string? apiUrl, int statusCode, int length, string body = "{}")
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
                    Body = body,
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