// <copyright file="CrawlerEngineRunScopeTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Linq;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

/// <summary>
/// 引擎启动时把请求体里的运行范围限制下发到调度器的测试.
/// </summary>
public class CrawlerEngineRunScopeTests
{
    private readonly Mock<IScheduler> scheduler = new ();
    private readonly Mock<IDownloader> downloader = new ();
    private readonly Mock<IParser> parser = new ();
    private readonly Mock<IStorageProvider> storage = new ();
    private readonly Mock<ILogger<CrawlerEngine>> logger = new ();

    /// <summary>
    /// 页数预算、每域名并发、白名单/黑名单都要落到调度器，不能只留在 currentConfig 里.
    /// </summary>
    [Fact]
    public async Task StartAsync_ForwardsRunScopeLimitsToScheduler()
    {
        this.scheduler.Setup(s => s.GetNextAsync()).ReturnsAsync((CrawlRequest?)null);
        var engine = new CrawlerEngine(
            this.scheduler.Object,
            this.downloader.Object,
            this.parser.Object,
            this.storage.Object,
            this.logger.Object);

        var config = new AdvancedCrawlConfiguration
        {
            MaxConcurrentTasks = 1,
            PerDomainMaxConcurrency = 1,
            MaxPages = 7,
            AllowedDomains = ["example.com"],
            BlockedPatterns = ["/private/"],
        };

        await engine.StartAsync(config);

        this.scheduler.Verify(s => s.SetPerDomainConcurrency(1), Times.Once);
        this.scheduler.Verify(s => s.SetMaxPages(7), Times.Once);

        // 表达式树里不能调带可选参数的方法（.NET 9 的 TimeSpan.FromMilliseconds 多了一个重载），先算好再比
        var bodyDelay = TimeSpan.FromMilliseconds(500);
        this.scheduler.Verify(s => s.SetDefaultRequestDelay(bodyDelay), Times.Once);
        this.scheduler.Verify(
            s => s.ApplyUrlFilter(
                It.Is<string[]>(a => a.Length == 1 && a[0] == "example.com"),
                It.Is<string[]>(b => b.Length == 1 && b[0] == "/private/")),
            Times.Once);

        await engine.StopAsync(false);
        await engine.DisposeAsync();
    }

    /// <summary>
    /// 请求体里没填白名单时，下发的必须是空数组（由调度器解释成"沿用现有规则"），
    /// 而不是把配置里的白名单清掉.
    /// </summary>
    [Fact]
    public async Task StartAsync_WithoutAllowList_PassesEmptyArrays()
    {
        this.scheduler.Setup(s => s.GetNextAsync()).ReturnsAsync((CrawlRequest?)null);
        var engine = new CrawlerEngine(
            this.scheduler.Object,
            this.downloader.Object,
            this.parser.Object,
            this.storage.Object,
            this.logger.Object);

        await engine.StartAsync(new AdvancedCrawlConfiguration { MaxConcurrentTasks = 1 });

        this.scheduler.Verify(
            s => s.ApplyUrlFilter(
                It.Is<string[]>(a => a.Length == 0),
                It.Is<string[]>(b => b.Length == 0)),
            Times.Once);

        await engine.StopAsync(false);
        await engine.DisposeAsync();
    }
}
