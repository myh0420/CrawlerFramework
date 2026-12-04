using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// 确定性 HTTP 失败不重投的引擎级测试。
/// </summary>
public class PermanentFailureTests
{
    [Fact]
    public async Task ProcessRequest_Permanent404_FailsWithoutRetry()
    {
        var (parser, retryable) = await RunEngineWithStatusAsync(404);

        Assert.False(retryable);
        parser.Verify(p => p.ParseAsync(It.IsAny<DownloadResult>()), Times.Never);
    }

    [Fact]
    public async Task ProcessRequest_Temporary503_KeepsRetryAvailable()
    {
        var (parser, retryable) = await RunEngineWithStatusAsync(503);

        Assert.True(retryable);
        parser.Verify(p => p.ParseAsync(It.IsAny<DownloadResult>()), Times.Never);
    }

    private static async Task<(Mock<IParser> Parser, bool Retryable)> RunEngineWithStatusAsync(int statusCode)
    {
        var request = new CrawlRequest
        {
            Url = "https://example.com/resource",
            Depth = 0,
            MaxRetries = 3,
        };

        var scheduler = new Mock<IScheduler>();
        scheduler.SetupSequence(s => s.GetNextAsync())
            .ReturnsAsync(request)
            .ReturnsAsync((CrawlRequest?)null);

        var retryableSignal = new TaskCompletionSource<bool>();
        scheduler
            .Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<CrawlRequest, string, bool>((_, _, retryable) => retryableSignal.TrySetResult(retryable))
            .ReturnsAsync(false);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = request.Url,
                IsSuccess = false,
                StatusCode = statusCode,
                ErrorMessage = $"HTTP {statusCode}",
            });

        var parser = new Mock<IParser>();
        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            parser.Object,
            new Mock<IStorageProvider>().Object,
            new Mock<ILogger<CrawlerEngine>>().Object);

        await engine.StartAsync(1);
        var retryable = await retryableSignal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await engine.DisposeAsync();

        return (parser, retryable);
    }
}