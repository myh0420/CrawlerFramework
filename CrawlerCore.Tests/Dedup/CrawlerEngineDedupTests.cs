// <copyright file="CrawlerEngineDedupTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Dedup;

using System.Collections.Concurrent;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

/// <summary>
/// 引擎级内容去重：同指纹的第二页仍入库，但正文与原始字节清空，并记下首个 URL.
/// </summary>
public sealed class CrawlerEngineDedupTests
{
    /// <summary>
    /// 两页内容指纹相同：第一页完整，第二页只留元数据 + duplicateOf.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task SameFingerprint_SecondPageKeepsMetadataOnly()
    {
        var saved = await RunAsync(
            new[] { "https://a.test/one", "https://a.test/two" },
            sameContent: true,
            removeDuplicateContent: true);

        Assert.Equal(2, saved.Count);
        var keeper = saved.Single(r => r.Request!.Url.EndsWith("/one", StringComparison.Ordinal));
        var duplicate = saved.Single(r => r.Request!.Url.EndsWith("/two", StringComparison.Ordinal));

        Assert.Equal("正文正文正文", keeper.ParseResult!.TextContent);
        Assert.Equal("同一份内容", keeper.DownloadResult!.Content);

        // 重复页：正文不重复存，但身份信息全在
        Assert.Empty(duplicate.ParseResult!.TextContent);
        Assert.Empty(duplicate.DownloadResult!.Content);
        Assert.Empty(duplicate.DownloadResult.RawData);
        Assert.Empty(duplicate.DownloadResult.ContentFile);
        Assert.Equal(200, duplicate.DownloadResult.StatusCode);
        Assert.Equal("same-fingerprint", duplicate.DownloadResult.ContentSha256);
        Assert.Equal("https://a.test/one", duplicate.ParseResult.ExtractedData["duplicateOf"]);
    }

    /// <summary>
    /// 关掉开关就完全不碰：两页都保留正文.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task RemoveDuplicateContentDisabled_KeepsBothBodies()
    {
        var saved = await RunAsync(
            new[] { "https://a.test/one", "https://a.test/two" },
            sameContent: true,
            removeDuplicateContent: false);

        Assert.Equal(2, saved.Count);
        Assert.All(saved, r => Assert.Equal("同一份内容", r.DownloadResult!.Content));
        Assert.All(saved, r => Assert.False(r.ParseResult!.ExtractedData.ContainsKey("duplicateOf")));
    }

    /// <summary>
    /// 内容不同就不该被判重复：指纹不同是唯一的判断依据.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task DifferentFingerprint_KeepsBothBodies()
    {
        var saved = await RunAsync(
            new[] { "https://a.test/one", "https://a.test/two" },
            sameContent: false,
            removeDuplicateContent: true);

        Assert.Equal(2, saved.Count);
        Assert.All(saved, r => Assert.Equal("同一份内容", r.DownloadResult!.Content));
    }

    /// <summary>
    /// 两个站点抓到同样内容：全局范围下会被判重复，按站点分表则各自保留。
    /// </summary>
    /// <returns>异步任务.</returns>
    [Theory]
    [InlineData("global", 1)]
    [InlineData("host", 2)]
    public async Task TwoHostsSameContent_ScopeDecidesWhetherSecondIsDropped(string scope, int bodiesKept)
    {
        var saved = await RunAsync(
            new[] { "https://a.test/one", "https://b.test/two" },
            sameContent: true,
            removeDuplicateContent: true,
            dedupScope: scope);

        Assert.Equal(2, saved.Count);
        Assert.Equal(bodiesKept, saved.Count(r => !string.IsNullOrEmpty(r.DownloadResult!.Content)));

        var duplicate = saved.SingleOrDefault(r => r.ParseResult!.ExtractedData.ContainsKey("duplicateOf"));
        if (scope == "global")
        {
            Assert.NotNull(duplicate);
            Assert.Equal("https://a.test/one", duplicate!.ParseResult!.ExtractedData["duplicateOf"]);
        }
        else
        {
            Assert.Null(duplicate);
        }
    }

    /// <summary>
    /// 站点规则的阈值只对该站点生效：同一份内容在一个站点过门槛、另一个站点不过.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task HostRuleMinChars_AppliesOnlyToThatHost()
    {
        var saved = await RunAsync(
            new[] { "https://strict.test/one", "https://loose.test/two" },
            sameContent: true,
            removeDuplicateContent: true,
            dedupScope: "host",
            hostRules: [new DedupHostRule("strict.test", null, 4096, null)]);

        Assert.All(saved, r => Assert.Equal("同一份内容", r.DownloadResult!.Content));
        Assert.All(saved, r => Assert.False(r.ParseResult!.ExtractedData.ContainsKey("duplicateOf")));
    }

    /// <summary>
    /// 站点规则关掉去重：该站点既不进登记表、也不会被判重复，另一个站点因此也不会与它撞上.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task HostRuleDisabled_NeitherDropsNorRegistersContent()
    {
        var saved = await RunAsync(
            new[] { "https://skip.test/one", "https://keep.test/two" },
            sameContent: true,
            removeDuplicateContent: true,
            hostRules: [new DedupHostRule("skip.test", false, null, null)]);

        // skip.test 不进登记表，于是 keep.test 是它在表里的第一份：两页正文都在
        Assert.All(saved, r => Assert.Equal("同一份内容", r.DownloadResult!.Content));
        Assert.All(saved, r => Assert.False(r.ParseResult!.ExtractedData.ContainsKey("duplicateOf")));
    }

    private static async Task<List<CrawlResult>> RunAsync(
        string[] urls,
        bool sameContent,
        bool removeDuplicateContent,
        string dedupScope = "global",
        DedupHostRule[]? hostRules = null)
    {
        var queue = new ConcurrentQueue<CrawlRequest>(urls.Select(url => new CrawlRequest { Url = url }));

        var scheduler = new Mock<IScheduler>();
        scheduler.Setup(s => s.GetNextAsync()).ReturnsAsync(() => queue.TryDequeue(out var request) ? request : null);
        scheduler.Setup(s => s.CompleteAsync(It.IsAny<CrawlRequest>())).Returns(Task.CompletedTask);
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(false);

        var downloader = new Mock<IDownloader>();
        downloader.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync((CrawlRequest request) => new DownloadResult
            {
                Url = request.Url,
                Content = "同一份内容",
                ContentLength = 1024,
                ContentType = "text/html",
                StatusCode = 200,
                IsSuccess = true,

                // 这里直接给指纹：真实路径由下载器按字节算，本用例只验证"按指纹去重"这一步
                ContentSha256 = sameContent ? "same-fingerprint" : "fingerprint-" + request.Url,
            });

        var parser = new Mock<IParser>();
        parser.Setup(p => p.ParseAsync(It.IsAny<DownloadResult>()))
            .ReturnsAsync((DownloadResult download) => new ParseResult
            {
                Url = download.Url,
                Title = "标题",
                TextContent = "正文正文正文",
                Links = [],
                ExtractedData = [],
            });

        var saved = new List<CrawlResult>();
        var storage = new Mock<IStorageProvider>();
        storage.Setup(s => s.SaveAsync(It.IsAny<CrawlResult>()))
            .Callback<CrawlResult>(result =>
            {
                lock (saved)
                {
                    saved.Add(result);
                }
            })
            .Returns(Task.CompletedTask);

        await using var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            parser.Object,
            storage.Object,
            NullLogger<CrawlerEngine>.Instance,
            enableAutoStop: false);

        await engine.StartAsync(new AdvancedCrawlConfiguration
        {
            MaxConcurrentTasks = 1,
            DataCleaningSettings = new DataCleaningSettings
            {
                RemoveDuplicateContent = removeDuplicateContent,
                DedupScope = dedupScope,
                DedupHostRules = hostRules ?? [],

                // 让用例里的短正文过门槛：默认 256 字符是为了挡真实站点的错误页
                MinDuplicateChars = 1,
            },
        });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (saved)
            {
                if (saved.Count >= urls.Length)
                {
                    break;
                }
            }

            await Task.Delay(50);
        }

        await engine.StopAsync(saveState: false);

        lock (saved)
        {
            return saved.ToList();
        }
    }
}