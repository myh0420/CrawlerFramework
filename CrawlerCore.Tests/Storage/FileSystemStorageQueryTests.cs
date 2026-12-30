// <copyright file="FileSystemStorageQueryTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Storage;

using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 文件存储的分页查询与错误汇总（监控页面依赖这两个新接口）.
/// </summary>
public sealed class FileSystemStorageQueryTests : IDisposable
{
    private readonly string tempDir;

    private readonly FileSystemStorage storage;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemStorageQueryTests"/> class.
    /// </summary>
    public FileSystemStorageQueryTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), "crawler-fs-query-" + Guid.NewGuid().ToString("N"));
        this.storage = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
    }

    /// <summary>
    /// 分页必须下推到存储：offset/limit 生效，且按处理时间倒序.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetRecentAsync_ReturnsNewestFirstAndHonorsPaging()
    {
        await this.storage.SaveAsync(Result("https://a.test/1", 200, true, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        await this.storage.SaveAsync(Result("https://a.test/2", 404, false, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)));
        await this.storage.SaveAsync(Result("https://a.test/3", 0, false, new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc)));

        var page1 = await this.storage.GetRecentAsync(0, 2);
        Assert.Equal(2, page1.Count);
        Assert.Equal("https://a.test/3", page1[0].Request.Url);
        Assert.Equal("https://a.test/2", page1[1].Request.Url);

        var page2 = await this.storage.GetRecentAsync(2, 2);
        Assert.Single(page2);
        Assert.Equal("https://a.test/1", page2[0].Request.Url);
    }

    /// <summary>
    /// onlyFailures 只返回失败记录.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetRecentAsync_OnlyFailures_FiltersSuccess()
    {
        await this.storage.SaveAsync(Result("https://a.test/ok", 200, true, DateTime.UtcNow));
        await this.storage.SaveAsync(Result("https://a.test/bad", 403, false, DateTime.UtcNow));

        var failures = await this.storage.GetRecentAsync(0, 10, onlyFailures: true);

        Assert.Single(failures);
        Assert.Equal(403, failures[0].DownloadResult.StatusCode);
    }

    /// <summary>
    /// 错误汇总：总数、错误数与按状态码分类的分布都要是真实数据.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetErrorSummaryAsync_AggregatesRealStatusCodes()
    {
        await this.storage.SaveAsync(Result("https://a.test/ok", 200, true, DateTime.UtcNow));
        await this.storage.SaveAsync(Result("https://a.test/404", 404, false, DateTime.UtcNow));
        await this.storage.SaveAsync(Result("https://a.test/403", 403, false, DateTime.UtcNow));
        await this.storage.SaveAsync(Result("https://a.test/net", 0, false, DateTime.UtcNow));

        var summary = await this.storage.GetErrorSummaryAsync();

        Assert.Equal(4, summary.TotalProcessed);
        Assert.Equal(3, summary.TotalErrors);
        Assert.Equal(75d, summary.ErrorRate);
        Assert.Equal(3, summary.Distribution.Count);

        var byType = summary.Distribution.ToDictionary(b => b.ErrorType, b => b.Count);
        Assert.Equal(1, byType["Http"]);
        Assert.Equal(1, byType["AntiBot"]);
        Assert.Equal(1, byType["Network"]);
    }

    /// <summary>
    /// 换一个存储实例（模拟进程重启）后，索引仍能从 url 状态文件重建，分页结果不变.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetRecentAsync_NewInstance_RebuildsIndexFromUrlStates()
    {
        await this.storage.SaveAsync(Result("https://a.test/1", 200, true, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        await this.storage.SaveAsync(Result("https://a.test/2", 500, false, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)));

        var reopened = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);

        Assert.Equal(2, await reopened.GetTotalCountAsync());
        var page = await reopened.GetRecentAsync(0, 1);
        Assert.Single(page);
        Assert.Equal("https://a.test/2", page[0].Request.Url);

        var failures = await reopened.GetRecentAsync(0, 10, onlyFailures: true);
        Assert.Single(failures);
        Assert.Equal(500, failures[0].DownloadResult.StatusCode);
    }

    /// <summary>
    /// 老数据集只有内容文件、没有 url 状态文件时，索引要能退回扫描内容文件建立.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetRecentAsync_LegacyContentOnly_StillIndexed()
    {
        await this.storage.SaveAsync(Result("https://legacy.test/1", 200, true, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)));

        // 删掉状态文件，只留 content/*.json，模拟旧版本落盘的数据
        var statesDir = Path.Combine(this.tempDir, "metadata", "url_states");
        foreach (var file in Directory.GetFiles(statesDir, "*.json"))
        {
            File.Delete(file);
        }

        var reopened = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);

        var page = await reopened.GetRecentAsync(0, 10);
        Assert.Single(page);
        Assert.Equal("https://legacy.test/1", page[0].Request.Url);
        Assert.Equal(1, await reopened.GetTotalCountAsync());
    }

    /// <summary>
    /// 按域名查询只返回该域名的记录，且遵守 limit.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetByDomainAsync_FiltersByHost()
    {
        await this.storage.SaveAsync(Result("https://a.test/1", 200, true, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)));
        await this.storage.SaveAsync(Result("https://b.test/1", 200, true, new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc)));
        await this.storage.SaveAsync(Result("https://a.test/2", 200, true, new DateTime(2026, 3, 3, 0, 0, 0, DateTimeKind.Utc)));

        var results = (await this.storage.GetByDomainAsync("a.test", 10)).ToList();
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.StartsWith("https://a.test/", r.Request.Url, StringComparison.Ordinal));

        var limited = (await this.storage.GetByDomainAsync("a.test", 1)).ToList();
        Assert.Single(limited);
        Assert.Equal("https://a.test/2", limited[0].Request.Url);
    }

    /// <summary>
    /// 删除后索引与统计同步更新.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task DeleteAsync_RemovesFromIndex()
    {
        await this.storage.SaveAsync(Result("https://a.test/keep", 200, true, DateTime.UtcNow));
        await this.storage.SaveAsync(Result("https://a.test/drop", 200, true, DateTime.UtcNow.AddSeconds(1)));

        Assert.True(await this.storage.DeleteAsync("https://a.test/drop"));

        Assert.Equal(1, await this.storage.GetTotalCountAsync());
        var page = await this.storage.GetRecentAsync(0, 10);
        Assert.Single(page);
        Assert.Equal("https://a.test/keep", page[0].Request.Url);
    }

    /// <summary>
    /// 空壳页（HTTP 成功但只拿到 JS 壳）单独计数，不能被算成成功内容.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetErrorSummaryAsync_CountsShellOnlyPagesSeparately()
    {
        await this.storage.SaveAsync(Result("https://a.test/ok", 200, true, DateTime.UtcNow));

        var shell = Result("https://a.test/spa", 200, true, DateTime.UtcNow.AddSeconds(1));
        shell.DownloadResult.ContentQuality = ContentQuality.ShellOnly;
        await this.storage.SaveAsync(shell);

        var summary = await this.storage.GetErrorSummaryAsync();

        Assert.Equal(2, summary.TotalProcessed);
        Assert.Equal(1, summary.TotalErrors);
        Assert.Equal("ContentInsufficient", summary.Distribution.Single().ErrorType);
        Assert.Equal(1, summary.Distribution.Single().Count);

        // 重启后从 url 状态文件重建索引，标记不能丢
        var reopened = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        var reopenedSummary = await reopened.GetErrorSummaryAsync();
        Assert.Equal("ContentInsufficient", reopenedSummary.Distribution.Single().ErrorType);
    }

    /// <summary>
    /// 429 带着 RateLimited 落库后必须留在限流桶里，不能被算成反爬（重启重建索引也不能变味）.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetErrorSummaryAsync_KeepsRateLimitedOutOfAntiBot()
    {
        await this.storage.SaveAsync(Result("https://a.test/forbidden", 403, false, DateTime.UtcNow));

        var limited = Result("https://a.test/limited", 429, false, DateTime.UtcNow.AddSeconds(1));
        limited.DownloadResult.ErrorType = "RateLimited";
        limited.DownloadResult.ErrorMessage = "Too Many Requests";
        await this.storage.SaveAsync(limited);

        var summary = await this.storage.GetErrorSummaryAsync();
        var byType = summary.Distribution.ToDictionary(b => b.ErrorType, b => b.Count);
        Assert.Equal(1, byType["AntiBot"]);
        Assert.Equal(1, byType["RateLimited"]);
        Assert.False(byType.ContainsKey("Unknown"));

        // 重启：状态文件与内容元信息都要把 ErrorType 带回来
        var reopened = new FileSystemStorage(this.tempDir, NullLogger<FileSystemStorage>.Instance);
        var reopenedByType = (await reopened.GetErrorSummaryAsync()).Distribution
            .ToDictionary(b => b.ErrorType, b => b.Count);
        Assert.Equal(1, reopenedByType["AntiBot"]);
        Assert.Equal(1, reopenedByType["RateLimited"]);
    }

    /// <summary>
    /// 超时的两个阶段各占一个桶，合计口径由调用方相加.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task GetErrorSummaryAsync_SplitsTimeoutPhases()
    {
        var header = Result("https://a.test/slow-header", 0, false, DateTime.UtcNow);
        header.DownloadResult.ErrorType = "TimeoutHeader";
        header.DownloadResult.ErrorMessage = "请求超时：2s 内没有收到响应头";
        await this.storage.SaveAsync(header);

        var body = Result("https://a.test/slow-body", 0, false, DateTime.UtcNow.AddSeconds(1));
        body.DownloadResult.ErrorType = "TimeoutBody";
        body.DownloadResult.ErrorMessage = "读取响应体超过 30s 没有收到数据";
        await this.storage.SaveAsync(body);

        var byType = (await this.storage.GetErrorSummaryAsync()).Distribution
            .ToDictionary(b => b.ErrorType, b => b.Count);
        Assert.Equal(1, byType["TimeoutHeader"]);
        Assert.Equal(1, byType["TimeoutBody"]);
        Assert.False(byType.ContainsKey("Network"));
    }

    /// <summary>
    /// 释放临时目录.
    /// </summary>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.tempDir))
            {
                Directory.Delete(this.tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响测试结果
        }
    }

    private static CrawlResult Result(string url, int statusCode, bool isSuccess, DateTime processedAt) => new()
    {
        Request = new CrawlRequest { Url = url },
        DownloadResult = new DownloadResult
        {
            StatusCode = statusCode,
            IsSuccess = isSuccess,
            ContentType = "text/html",
            Content = "<html></html>",
        },
        ProcessedAt = processedAt,
    };
}