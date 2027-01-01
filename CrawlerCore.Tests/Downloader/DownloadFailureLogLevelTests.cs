// <copyright file="DownloadFailureLogLevelTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Downloader;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.Retry;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// 第 139 项：确定性失败按警告记，别把「站点说没有这页」写成产品故障.
/// </summary>
/// <remarks>
/// <para>
/// 这批的起因是一段被当成 bug 追问的日志：
/// <c>fail: Download failed for .../ErrorStats NotFound</c>。那条 404 其实是种子路径写错了
/// （<c>ErrorStats</c> 是 <c>HomeController</c> 的 action，不是控制器名），失败本身没错，
/// 错的是把它打成 <c>LogError</c>——在默认级别下看着像爬虫自己出了故障。
/// </para>
/// <para>
/// 判据是日志级别本身：同一份 <see cref="RecordingLogger"/> 分别收 404 与 500，
/// 前者只该有警告、后者只该有错误。级别是「谁的责任」的表达，不是「结果好坏」的表达。
/// </para>
/// </remarks>
public class DownloadFailureLogLevelTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(
        Path.GetTempPath(), "crawler-loglevel", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.blobRoot))
            {
                Directory.Delete(this.blobRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// 404（内置黑名单判定为不可重试）只记警告，不记错误.
    /// </summary>
    [Fact]
    public async Task Download_404_LogsWarningNotError()
    {
        await using var server = new FixedStatusServer(404);
        var logger = new RecordingLogger();
        var downloader = this.CreateDownloader(logger, maxRetries: 2);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(404, result.StatusCode);
        Assert.Equal(1, server.Hits);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("不再重试", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Download failed", StringComparison.Ordinal));
    }

    /// <summary>
    /// 500（可重试）仍记错误：这类失败是"这次没走通"，不是站点给出的结论.
    /// </summary>
    [Fact]
    public async Task Download_500_LogsError()
    {
        await using var server = new FixedStatusServer(500);
        var logger = new RecordingLogger();
        var downloader = this.CreateDownloader(logger, maxRetries: 2);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(500, result.StatusCode);
        Assert.Equal(3, server.Hits);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Download failed", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("不再重试", StringComparison.Ordinal));
    }

    /// <summary>
    /// 404 被显式列进白名单时，它是"要重试的"，级别跟着判据回到错误.
    /// </summary>
    /// <remarks>
    /// 这一条防的是「把级别写成硬编码的 404 特例」：级别必须从同一个可重试判据推出来，
    /// 否则用户配了 <c>["404"]</c> 会看到"一边在重试、一边说不再重试"。
    /// </remarks>
    [Fact]
    public async Task Download_404InWhitelist_LogsError()
    {
        await using var server = new FixedStatusServer(404);
        var logger = new RecordingLogger();
        var downloader = this.CreateDownloader(logger, maxRetries: 2, retryableStatusCodes: ["404"]);

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(404, result.StatusCode);
        Assert.Equal(3, server.Hits);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Download failed", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("不再重试", StringComparison.Ordinal));
    }

    private AdvancedDownloader CreateDownloader(
        RecordingLogger logger,
        int maxRetries,
        string[]? retryableStatusCodes = null)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 1,
        };
        config.RetryPolicy.MaxRetries = maxRetries;
        if (retryableStatusCodes is not null)
        {
            config.RetryPolicy.RetryableStatusCodes = retryableStatusCodes;
        }

        var downloader = new AdvancedDownloader(
            logger,
            config,
            new SimpleHttpClientManager(maxClients: 1),
            new RotatingUserAgentService(null),
            proxyManager: null,
            retryStrategy: new AdaptiveRetryStrategy(null, baseMaxRetries: 3),
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 1));

        // 退避压到毫秒级：用例要验的是「记了什么级别」，不是「等了多久」
        downloader.ApplyRetryPolicy(new RunRetryOptions(
            maxRetries,
            new RetryBackoff(TimeSpan.FromMilliseconds(10), 1d, TimeSpan.FromMilliseconds(20))));

        return downloader;
    }
}

/// <summary>
/// 只做一件事的日志器：把每次记录的级别与正文留下来，供用例断言.
/// </summary>
internal sealed class RecordingLogger : ILogger<AdvancedDownloader>
{
    /// <summary>
    /// Gets 已记录的条目，按发生顺序.
    /// </summary>
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        this.Entries.Add((logLevel, formatter(state, exception)));
    }
}
