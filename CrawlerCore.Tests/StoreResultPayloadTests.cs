using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// 存储阶段必须拿到完整下载结果的回归测试。
/// </summary>
/// <remarks>
/// 曾经 <c>StoreResultAsync</c> 只把 Request/ParseResult 塞进 CrawlResult，DownloadResult 走默认的
/// <c>new()</c>：落库记录一律 StatusCode=0、IsSuccess=false、ContentLength=0、ContentQuality=Normal，
/// 结果是错误统计把所有成功页算成 Network 失败，空壳标记也传不到存储侧。
/// </remarks>
public class StoreResultPayloadTests
{
    [Fact]
    public async Task ProcessRequest_Success_PersistsDownloadResultIntoStorage()
    {
        var stored = await RunEngineAsync(new DownloadResult
        {
            Url = "https://example.com/spa",
            IsSuccess = true,
            StatusCode = 200,
            ContentType = "text/html",
            Content = "<html><body>加载中</body></html>",
            ContentLength = 36,
            DownloadTimeMs = 12,
            ContentQuality = ContentQuality.ShellOnly,
        });

        Assert.Equal(200, stored.DownloadResult.StatusCode);
        Assert.True(stored.DownloadResult.IsSuccess);
        Assert.Equal(36, stored.DownloadResult.ContentLength);
        Assert.Equal(12, stored.DownloadResult.DownloadTimeMs);
        Assert.Equal(ContentQuality.ShellOnly, stored.DownloadResult.ContentQuality);
        Assert.Equal("<html><body>加载中</body></html>", stored.DownloadResult.Content);
    }

    [Fact]
    public async Task ProcessRequest_SuccessWithoutCapture_StoredMetadataIsNotAFailedRecord()
    {
        var stored = await RunEngineAsync(new DownloadResult
        {
            Url = "https://example.com/normal",
            IsSuccess = true,
            StatusCode = 200,
            Content = "<html><body>正文</body></html>",
            ContentLength = 25,
        });

        Assert.True(stored.DownloadResult.IsSuccess);
        Assert.NotEqual(0, stored.DownloadResult.StatusCode);
        Assert.Equal(ContentQuality.Normal, stored.DownloadResult.ContentQuality);
    }

    private static async Task<CrawlResult> RunEngineAsync(DownloadResult downloadResult)
    {
        var request = new CrawlRequest
        {
            Url = downloadResult.Url,
            Depth = 0,
            MaxRetries = 0,
        };

        var scheduler = new Mock<IScheduler>();
        scheduler.SetupSequence(s => s.GetNextAsync())
            .ReturnsAsync(request)
            .ReturnsAsync((CrawlRequest?)null);
        scheduler.Setup(s => s.CompleteAsync(It.IsAny<CrawlRequest>())).Returns(Task.CompletedTask);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>())).ReturnsAsync(downloadResult);

        var parser = new Mock<IParser>();
        parser.Setup(p => p.ParseAsync(It.IsAny<DownloadResult>()))
            .ReturnsAsync((DownloadResult d) => new ParseResult
            {
                Url = d.Url,
                Title = "标题",
                TextContent = "正文",
                ExtractedData = new Dictionary<string, object>(),
                Links = new List<string>(),
            });

        var storedSignal = new TaskCompletionSource<CrawlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new Mock<IStorageProvider>();
        storage.Setup(s => s.SaveAsync(It.IsAny<CrawlResult>()))
            .Callback<CrawlResult>(r => storedSignal.TrySetResult(r))
            .Returns(Task.CompletedTask);

        await using var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            parser.Object,
            storage.Object,
            new Mock<ILogger<CrawlerEngine>>().Object);

        await engine.StartAsync(1);
        var stored = await storedSignal.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await engine.StopAsync(false);

        return stored;
    }
}