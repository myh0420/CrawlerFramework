using System.Collections.Concurrent;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// 种子请求没有自带 Configuration 时，引擎必须回落到本次运行的配置，
/// 否则"跟随链接"这一步会被静默跳过——加几个种子就只抓几个页面。
/// </summary>
public sealed class CrawlerEngineLinkFollowingTests
{
    [Fact]
    public async Task SeedWithoutConfiguration_DiscoveriesAreEnqueuedWithConfiguration()
    {
        var seedUrl = "http://links.example.com/";
        var seed = new CrawlRequest { Url = seedUrl, Depth = 0, Priority = 10 };

        var queue = new ConcurrentQueue<CrawlRequest>();
        queue.Enqueue(seed);

        var enqueued = new ConcurrentQueue<CrawlRequest>();
        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.GetNextAsync())
            .ReturnsAsync(() => queue.TryDequeue(out var next) ? next : null!);
        scheduler.Setup(s => s.CompleteAsync(It.IsAny<CrawlRequest>())).Returns(Task.CompletedTask);
        scheduler.Setup(s => s.AddUrlsAsync(It.IsAny<IEnumerable<CrawlRequest>>()))
            .ReturnsAsync((IEnumerable<CrawlRequest> requests) =>
            {
                var list = requests.ToList();
                foreach (var r in list)
                {
                    enqueued.Enqueue(r);
                }

                return list.Count;
            });

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = seedUrl,
                IsSuccess = true,
                StatusCode = 200,
                Content = "<html><body>ok</body></html>",
                ContentLength = 30,
            });

        var parser = new Mock<IParser>();
        parser.Setup(p => p.ParseAsync(It.IsAny<DownloadResult>()))
            .ReturnsAsync(new ParseResult
            {
                Url = seedUrl,
                Title = "t",
                Content = "ok",
                Links = ["http://links.example.com/a", "http://links.example.com/b"],
            });

        var storage = new Mock<IStorageProvider>();
        storage.Setup(s => s.SaveAsync(It.IsAny<CrawlResult>())).Returns(Task.CompletedTask);

        await using var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            parser.Object,
            storage.Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false);

        var config = new AdvancedCrawlConfiguration { MaxDepth = 2, MaxConcurrentTasks = 1 };
        await engine.StartAsync(config);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (enqueued.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await engine.StopAsync(false);

        Assert.Equal(2, enqueued.Count);
        Assert.All(enqueued, request =>
        {
            Assert.NotNull(request.Configuration);
            Assert.Equal(1, request.Depth);
        });
        Assert.Contains(enqueued, r => r.Url == "http://links.example.com/a");
    }
}