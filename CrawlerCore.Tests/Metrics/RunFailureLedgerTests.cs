using System.Collections.Concurrent;
using System.Net.Http;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Metrics;
using CrawlerFramework.CrawlerCore.Retry;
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

        // 跳转链被拒是明确的 Redirect，302 若按状态码硬猜会变成 Parse —— 那是把"不许跟"记成"解析失败"。
        // 第 101 项把 Redirect 收进分类表：它本来就是明确类型，记 Unknown 等于把"不许跟的跳转"说成"不知道哪来的错"。
        ledger.Record("http://a.test/1", 302, "Redirect", "Redirect chain rejected");

        Assert.Equal(1, ledger.GetCounts()["Redirect"]);
        Assert.False(ledger.GetCounts().ContainsKey("Parse"));
        Assert.False(ledger.GetCounts().ContainsKey("Unknown"));
    }

    [Fact]
    public void Record_HttpStatusPlaceholder_IsClassifiedByStatusCode()
    {
        var ledger = new RunFailureLedger();

        // HttpStatus 是 ErrorType 枚举的占位名（"这是 HTTP 状态类失败"），不是分类。
        // 以前把它当明确类型，403 会被记成 Unknown —— 账本和分布对同一件事给两个名字。
        ledger.Record("http://a.test/1", 403, "HttpStatus", null);

        Assert.Equal(1, ledger.GetCounts()["AntiBot"]);
        Assert.False(ledger.GetCounts().ContainsKey("Unknown"));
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
    public void RecordDeferred_CountsSeparatelyFromTerminalFailures()
    {
        var ledger = new RunFailureLedger();

        ledger.Record("http://a.test/dead", 403, "AntiBot", null);
        ledger.RecordDeferred("http://a.test/wait", 429, "AntiBot", "still retrying");

        // 两栏不能互相污染：终局 1 条，重投中 1 次
        Assert.Equal(1, ledger.Total);
        Assert.Equal(1, ledger.DeferredTotal);
        Assert.Equal(1, ledger.GetCounts()["AntiBot"]);
        Assert.Equal(1, ledger.GetDeferredCounts()["AntiBot"]);
        Assert.Equal("http://a.test/wait", ledger.GetDeferredRecent(1)[0].Url);
    }

    [Fact]
    public void Reset_ClearsDeferredToo()
    {        var ledger = new RunFailureLedger();
        ledger.RecordDeferred("http://a.test/wait", 429, "AntiBot", null);

        ledger.Reset();

        Assert.Equal(0, ledger.DeferredTotal);
        Assert.Empty(ledger.GetDeferredCounts());
        Assert.Empty(ledger.GetDeferredRecent());
    }

    /// <summary>
    /// 第 148 项：终局那一跳是被熔断拦下的，死信类型仍按上一次真实失败记.
    /// </summary>
    /// <remarks>
    /// 真实链路：一个域名解析不了的 URL → 重投（deferred 记 DnsError）→ 期间的失败把域名熔断打开 →
    /// 最后一次在预检就被拦下、一次请求都没发。若按最后一次记，账本上只会写"熔断跳过"，
    /// 而它当初是 DNS 问题还是连接问题、还是超时，全丢了。实测就是这么丢的。
    /// </remarks>
    [Fact]
    public void Record_CircuitOpenAsFinal_KeepsTheRealFailureType()
    {
        var ledger = new RunFailureLedger();
        const string url = "http://dns-fail.invalid/x";

        ledger.RecordDeferred(url, 500, "DnsError", "No such host is known.");
        ledger.Record(url, 0, "CircuitOpen", "域名熔断中，未发起请求");

        var counts = ledger.GetCounts();
        Assert.Equal(1, counts["DnsError"]);
        Assert.False(counts.ContainsKey("CircuitOpen"), "熔断跳过不该顶掉真实的失败原因");
        Assert.Equal(1, ledger.CircuitOpenFinalTotal);

        // 原始失败文案要带出来，别只剩一句"最后一次被熔断拦下"
        var sample = ledger.GetRecent(1)[0];
        Assert.Contains("No such host is known", sample.Message, StringComparison.Ordinal);

        // 下载器异常路径把状态码兜底填 500，但 DNS 失败根本没有响应可得，不许搬过来
        Assert.Equal(0, sample.StatusCode);
    }

    /// <summary>
    /// 有真实响应的类型（反爬 403）才把状态码搬过来 —— 那不是编的，是站点真返的.
    /// </summary>
    [Fact]
    public void Record_CircuitOpenAsFinal_KeepsHttpStatusWhenThereWasOne()
    {
        var ledger = new RunFailureLedger();
        const string url = "http://a.test/blocked";

        // 403 是站点真返的，搬过来不算编；0 的状态码（DNS 失败那种兜底 500）不能搬
        ledger.RecordDeferred(url, 403, "AntiBot", "返回疑似反爬页面");
        ledger.Record(url, 500, "CircuitOpen", "域名熔断中，未发起请求");

        var sample = ledger.GetRecent(1)[0];
        Assert.Equal("AntiBot", sample.ErrorType);
        Assert.Equal(403, sample.StatusCode);
    }

    /// <summary>
    /// 没有上一次真实样本时（第一次就被拦），照实记成熔断跳过 —— 那是一句真话，只是信息少.
    /// </summary>
    [Fact]
    public void Record_CircuitOpenWithoutPrior_StaysCircuitOpen()
    {
        var ledger = new RunFailureLedger();

        ledger.Record("http://a.test/blocked", 0, "CircuitOpen", "域名熔断中，未发起请求");

        Assert.Equal(1, ledger.GetCounts()["CircuitOpen"]);
        Assert.Equal(1, ledger.CircuitOpenFinalTotal);
    }

    [Fact]
    public void Reset_ClearsCircuitOpenFinalToo()
    {
        var ledger = new RunFailureLedger();
        ledger.Record("http://a.test/blocked", 0, "CircuitOpen", "域名熔断中，未发起请求");

        ledger.Reset();

        Assert.Equal(0, ledger.CircuitOpenFinalTotal);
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
        // 重投中的失败不进"死信"一栏（记了的话一条 URL 会被记成三条，"反爬 N 条"就变成"重试了 N 次"），
        // 但必须进"重投中"那一栏：否则这条 URL 既不成功也不失败，页面上是个悬空条目
        var (engine, ledger, _) = BuildEngine(failAsyncReturns: true, errorType: "AntiBot", statusCode: 403);
        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (ledger.DeferredTotal == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            await engine.StopAsync(false);
        }

        Assert.Equal(0, ledger.Total);
        Assert.Equal(1, ledger.DeferredTotal);
        Assert.Equal(1, ledger.GetDeferredCounts()["AntiBot"]);
    }

    [Fact]
    public async Task Engine_DownloadException_IsRequeuedBySchedulerOnlyOnce()
    {
        // 异常这条链路原来会自己 AddUrlAsync + RetryCount++ 重投一次，而 ProcessRequestAsync 的
        // FailAsync 又会重投一次 → 同一 URL 排两遍。用一个真的会抛的下载器把这条链路打出来。
        var queue = new ConcurrentQueue<CrawlRequest>();
        queue.Enqueue(new CrawlRequest { Url = "http://ledger.test/boom", Depth = 0, Priority = 10 });

        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.GetNextAsync())
            .ReturnsAsync(() => queue.TryDequeue(out var next) ? next : null!);
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(true);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ThrowsAsync(new HttpRequestException("connection reset"));

        // 必须带上重试策略：修前的手动重投是 Ui 在 `retryStrategy != null && ShouldRetryAsync(...)` 里，
        // 不传就复现不出来（DI 装配里是注册了 AdaptiveRetryStrategy 单例的）
        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            new Mock<IParser>().Object,
            new Mock<IStorageProvider>().Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false,
            retryStrategy: new AdaptiveRetryStrategy(null, 3));
        await using (engine)
        {
            await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
                if (scheduler.Invocations.Any(i => i.Method.Name == nameof(IScheduler.FailAsync)))
                {
                    break;
                }
            }

            await Task.Delay(300);
            await engine.StopAsync(false);
        }

        scheduler.Verify(
            s => s.AddUrlAsync(It.IsAny<CrawlRequest>()),
            Times.Never);
        scheduler.Verify(
            s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Once);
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
