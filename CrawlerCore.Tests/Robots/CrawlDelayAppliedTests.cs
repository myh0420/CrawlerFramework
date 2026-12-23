// <copyright file="CrawlDelayAppliedTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Robots;

using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Robots;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

/// <summary>
/// 引擎把 robots.txt 的 Crawl-delay 接到域名限速上的测试.
/// </summary>
public class CrawlDelayAppliedTests
{
    /// <summary>
    /// 配置值更小时按站点声明走.
    /// </summary>
    [Fact]
    public async Task CrawlDelay_LargerThanConfigured_IsAppliedToDomainGate()
    {
        var calls = new List<(string Domain, TimeSpan Delay)>();
        var signal = new TaskCompletionSource();

        await RunEngineAsync(
            robotsBody: "User-agent: *\nAllow: /\nCrawl-delay: 3\n",
            requestDelay: TimeSpan.Zero,
            respectCrawlDelay: true,
            urlCount: 1,
            onSetDomainDelay: (domain, delay) =>
            {
                lock (calls)
                {
                    calls.Add((domain, delay));
                }

                signal.TrySetResult();
            });

        await signal.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (calls)
        {
            var call = Assert.Single(calls);
            Assert.Equal("example.com", call.Domain);
            Assert.Equal(TimeSpan.FromSeconds(3), call.Delay);
        }
    }

    /// <summary>
    /// 配置值更大时保持配置值，站点声明不能把间隔"放宽".
    /// </summary>
    [Fact]
    public async Task CrawlDelay_SmallerThanConfigured_KeepsConfiguredDelay()
    {
        var calls = new List<(string Domain, TimeSpan Delay)>();
        var signal = new TaskCompletionSource();

        await RunEngineAsync(
            robotsBody: "User-agent: *\nAllow: /\nCrawl-delay: 1\n",
            requestDelay: TimeSpan.FromSeconds(8),
            respectCrawlDelay: true,
            urlCount: 1,
            onSetDomainDelay: (domain, delay) =>
            {
                lock (calls)
                {
                    calls.Add((domain, delay));
                }

                signal.TrySetResult();
            });

        await signal.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (calls)
        {
            var call = Assert.Single(calls);
            Assert.Equal(TimeSpan.FromSeconds(8), call.Delay);
        }
    }

    /// <summary>
    /// 关掉开关后完全不碰域名限速.
    /// </summary>
    [Fact]
    public async Task CrawlDelay_WhenRespectDisabled_IsNeverApplied()
    {
        var appliedCount = 0;

        await RunEngineAsync(
            robotsBody: "User-agent: *\nAllow: /\nCrawl-delay: 3\n",
            requestDelay: TimeSpan.Zero,
            respectCrawlDelay: false,
            urlCount: 1,
            onSetDomainDelay: (_, _) => Interlocked.Increment(ref appliedCount));

        Assert.Equal(0, Volatile.Read(ref appliedCount));
    }

    /// <summary>
    /// 同一个域名的多个页面只调整一次限速（避免把反爬放大过的值反复打回原样）.
    /// </summary>
    [Fact]
    public async Task CrawlDelay_SameDomainMultiplePages_AppliedOnce()
    {
        var appliedCount = 0;

        await RunEngineAsync(
            robotsBody: "User-agent: *\nAllow: /\nCrawl-delay: 2\n",
            requestDelay: TimeSpan.Zero,
            respectCrawlDelay: true,
            urlCount: 3,
            onSetDomainDelay: (_, _) => Interlocked.Increment(ref appliedCount));

        Assert.Equal(1, Volatile.Read(ref appliedCount));
    }

    /// <summary>
    /// 起一个只跑一两个请求的引擎，下载故意失败（Crawl-delay 在下载之前就已应用）.
    /// </summary>
    private static async Task RunEngineAsync(
        string robotsBody,
        TimeSpan requestDelay,
        bool respectCrawlDelay,
        int urlCount,
        Action<string, TimeSpan> onSetDomainDelay)
    {
        var urls = new List<string>();
        for (var i = 1; i <= urlCount; i++)
        {
            urls.Add($"https://example.com/p/{i}");
        }

        var scheduler = new Mock<IScheduler>();
        var sequence = scheduler.SetupSequence(s => s.GetNextAsync());
        foreach (var url in urls)
        {
            sequence = sequence.ReturnsAsync(new CrawlRequest { Url = url, Depth = 0 });
        }

        sequence.ReturnsAsync((CrawlRequest?)null);

        scheduler
            .Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(false);

        scheduler
            .Setup(s => s.SetDomainDelay(It.IsAny<string>(), It.IsAny<TimeSpan>()))
            .Callback<string, TimeSpan>(onSetDomainDelay);

        var downloader = new Mock<IDownloader>();
        var downloadCalls = 0;
        downloader
            .Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Callback(() => Interlocked.Increment(ref downloadCalls))
            .ReturnsAsync(new DownloadResult
            {
                Url = "https://example.com/p/1",
                IsSuccess = false,
                StatusCode = 500,
                ErrorMessage = "stub",
            });

        var parser = new RobotsTxtParser(
            logger: null,
            httpClient: new HttpClient(new StaticRobotsHandler(robotsBody)));

        var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            new Mock<IParser>().Object,
            new Mock<IStorageProvider>().Object,
            new Mock<ILogger<CrawlerEngine>>().Object,
            robotsTxtParser: parser);

        var config = new AdvancedCrawlConfiguration
        {
            MaxConcurrentTasks = 1,
            RequestDelay = requestDelay,
            RespectRobotsTxt = true,
            RespectCrawlDelay = respectCrawlDelay,
        };

        await engine.StartAsync(config);

        // 给 worker 足够时间把每个请求都走到下载这一步（Crawl-delay 在下载之前就已应用）
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Volatile.Read(ref downloadCalls) < urlCount && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await engine.DisposeAsync();
    }

    /// <summary>
    /// 永远返回同一份 robots.txt 的假 handler.
    /// </summary>
    private sealed class StaticRobotsHandler : HttpMessageHandler
    {
        private readonly string body;

        public StaticRobotsHandler(string body)
        {
            this.body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(this.body, Encoding.UTF8, "text/plain"),
            });
        }
    }
}
