// <copyright file="FileSystemStorageQueryTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Storage;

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