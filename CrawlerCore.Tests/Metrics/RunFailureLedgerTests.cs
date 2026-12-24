using System.Collections.Concurrent;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Metrics;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Metrics;

/// <summary>
/// 运行期失败账本：/errors/statistics 的历史数字只覆盖落库记录，
/// 下载/解析的终局失败从不落库，于是"日志里有、数字里没有"。账本补的就是这一段。
/// </summary>
public sealed class RunFailureLedgerTests
{
    [Fact]
    public void Record_AntiBotErrorType_CountedAsAntiBot()
    {
        var ledger = new RunFailureLedger();

        ledger.Record("http://a.test/1", 403, "AntiBot", "JavaScript challenge detected");

        Assert.Equal(1, ledger.Total);
        Assert.Equal(1, ledger.GetCounts()["AntiBot"]);
        Assert.Equal("AntiBot", ledger.GetRecent(1)[0].ErrorType);
    }

    [Fact]
    public void Record_TypeNameIsCaseInsensitive_ButStoredInCanonicalSpelling()
    {
        var ledger = new RunFailureLedger();

        ledger.Record("http://a.test/1", 403, "antibot", null);

        // 大小写不敏感，但落进字典的必须是错误分类表里的正规写法，否则前端图例会多出一个 "antibot"
        Assert.Equal(1, ledger.GetCounts()["AntiBot"]);
    }

    [Theory]
    [InlineData("http://a.test/1", 403, "AntiBot")]
    [InlineData("http://a.test/2", 0, "Network")]
    [InlineData("http://a.test/3", 408, "Timeout")]
    [InlineData("http://a.test/4", 500, "Http")]
    public void Record_EmptyTypeIsClassifiedByStatusCode(string url, int statusCode, string expected)
    {
        var ledger = new RunFailureLedger();

        ledger.Record(url, statusCode, null, null);

        Assert.Equal(1, ledger.GetCounts()[expected]);
    }

    [Fact]
    public void Record_ExplicitTypeOutsideKnownList_DoesNotGetGuessedFromStatus()
    {
        var ledger = new RunFailureLedger();

        // 跳转链被拒是明确的 Redirect，302 若按状态码硬猜会变成 Parse —— 那是把"不许跟"记成"解析失败"
        ledger.Record("http://a.test/1", 302, "Redirect", "Redirect chain rejected");

        Assert.Equal(1, ledger.GetCounts()["Unknown"]);
        Assert.False(ledger.GetCounts().ContainsKey("Parse"));
    }

    [Fact]
    public void Record_AccumulatesPerType()
    {
        var ledger = new RunFailureLedger();

        ledger.Record("http://a.test/1", 403, "AntiBot", null);
        ledger.Record("http://a.test/2", 403, "AntiBot", null);
        ledger.Record("http://a.test/3", 0, "Parse", "parse returned no result");

        var counts = ledger.GetCounts();
        Assert.Equal(3, ledger.Total);
        Assert.Equal(2, counts["AntiBot"]);
        Assert.Equal(1, counts["Parse"]);
    }

    [Fact]
    public void GetRecent_IsBoundedAndNewestFirst()
    {
        var ledger = new RunFailureLedger();

        for (var i = 0; i < RunFailureLedger.MaxRecentSamples + 5; i++)
        {
            ledger.Record($"http://a.test/{i}", 403, "AntiBot", null);
        }

        var recent = ledger.GetRecent(100);
        Assert.Equal(RunFailureLedger.MaxRecentSamples, recent.Count);
        Assert.EndsWith($"/{RunFailureLedger.MaxRecentSamples + 4}", recent[0].Url, StringComparison.Ordinal);
        Assert.Equal(RunFailureLedger.MaxRecentSamples + 5, ledger.Total);
    }

    [Fact]
    public void Reset_ClearsCountsAndTotal()
    {
        var ledger = new RunFailureLedger();
        ledger.Record("http://a.test/1", 403, "AntiBot", null);

        ledger.Reset();

        Assert.Equal(0, ledger.Total);
        Assert.Empty(ledger.GetCounts());
        Assert.Empty(ledger.GetRecent());
    }

    [Fact]
    public async Task Engine_RecordsTerminalDownloadFailure()
    {
        var (engine, ledger, url) = BuildEngine(failAsyncReturns: false, errorType: "AntiBot", statusCode: 403);
        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (ledger.Total == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            await engine.StopAsync(false);
        }

        Assert.Equal(1, ledger.Total);
        Assert.Equal(1, ledger.GetCounts()["AntiBot"]);
        Assert.Equal(url, ledger.GetRecent(1)[0].Url);
        Assert.Equal(403, ledger.GetRecent(1)[0].StatusCode);
    }

    [Fact]
    public async Task Engine_DoesNotRecordWhenSchedulerRequeuesForRetry()
    {
        // 重投中的失败不算终局：记了的话一条 URL 会被记成三条，"反爬 N 条"就变成"重试了 N 次"
        var (engine, ledger, _) = BuildEngine(failAsyncReturns: true, errorType: "AntiBot", statusCode: 403);
        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });
            await Task.Delay(600);
            await engine.StopAsync(false);
        }

        Assert.Equal(0, ledger.Total);
    }

    private static (CrawlerEngine Engine, RunFailureLedger Ledger, string Url) BuildEngine(
        bool failAsyncReturns,
        string errorType,
        int statusCode)
    {
        const string url = "http://ledger.test/page";
        var queue = new ConcurrentQueue<CrawlRequest>();
        queue.Enqueue(new CrawlRequest { Url = url, Depth = 0, Priority = 10 });

        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.GetNextAsync())
            .ReturnsAsync(() => queue.TryDequeue(out var next) ? next : null!);
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(failAsyncReturns);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = url,
                IsSuccess = false,
                StatusCode = statusCode,
                ErrorType = errorType,
                ErrorMessage = "blocked",
            });

        var ledger = new RunFailureLedger();
        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            new Mock<IParser>().Object,
            new Mock<IStorageProvider>().Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false,
            failureLedger: ledger);

        return (engine, ledger, url);
    }
}
