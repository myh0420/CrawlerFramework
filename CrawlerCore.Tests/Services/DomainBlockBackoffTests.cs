// <copyright file="DomainBlockBackoffTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerDownloader.Headless;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

/// <summary>
/// 封禁驱动退避（429 / 反爬 → 域名整体冷却）的测试.
/// </summary>
public class DomainBlockBackoffTests
{
    /// <summary>
    /// 首次命中封禁，该域名在基础冷却时间内不可再请求，其他域名不受影响.
    /// </summary>
    [Fact]
    public void ReportBlock_FirstBlock_BlocksDomainForBaseCooldown()
    {
        var manager = NewManager(baseSeconds: 1, maxSeconds: 60, multiplier: 2);

        manager.ReportBlock("blocked.example.com");

        Assert.False(manager.CanProcessAsync("blocked.example.com", "default").Result);
        var remaining = manager.GetBlockCooldown("blocked.example.com");
        Assert.True(remaining > TimeSpan.FromMilliseconds(700), $"剩余冷却应接近 1 秒，实际 {remaining.TotalMilliseconds}ms");
        Assert.True(remaining <= TimeSpan.FromSeconds(1));

        // 退避按域名隔离
        Assert.True(manager.CanProcessAsync("other.example.com", "default").Result);
    }

    /// <summary>
    /// 连续命中时冷却时长按倍数增长，超过上限后不再增长.
    /// </summary>
    [Fact]
    public void ReportBlock_ConsecutiveBlocks_GrowCooldownUpToMax()
    {
        var manager = NewManager(baseSeconds: 1, maxSeconds: 3, multiplier: 2);

        manager.ReportBlock("grow.example.com");
        var first = manager.GetBlockCooldown("grow.example.com");

        manager.ReportBlock("grow.example.com");
        var second = manager.GetBlockCooldown("grow.example.com");

        manager.ReportBlock("grow.example.com");
        var third = manager.GetBlockCooldown("grow.example.com");

        manager.ReportBlock("grow.example.com");
        var fourth = manager.GetBlockCooldown("grow.example.com");

        Assert.True(first <= TimeSpan.FromSeconds(1));
        Assert.True(second > TimeSpan.FromSeconds(1.5) && second <= TimeSpan.FromSeconds(2));
        Assert.True(third > TimeSpan.FromSeconds(2.5) && third <= TimeSpan.FromSeconds(3));

        // 第 4 次理论值为 8 秒，被 max=3 秒封顶
        Assert.True(fourth <= TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// 恢复正常后按阈值逐级降档：两次命中(2 秒) → 两次成功降一级 → 再命中仍是 2 秒，而不是 4 秒.
    /// </summary>
    [Fact]
    public void ReportSuccess_AfterThreshold_StepsCooldownLevelDown()
    {
        var manager = NewManager(baseSeconds: 1, maxSeconds: 60, multiplier: 2, recoverAfterSuccesses: 2);

        manager.ReportBlock("recover.example.com");
        manager.ReportBlock("recover.example.com");
        Assert.True(manager.GetBlockCooldown("recover.example.com") > TimeSpan.FromSeconds(1.5));

        // 两次成功把冷却等级从 2 降到 1；再命中只回到 2 秒（未降档的话应是 4 秒）
        manager.ReportSuccess("recover.example.com");
        manager.ReportSuccess("recover.example.com");
        manager.ReportBlock("recover.example.com");

        var remaining = manager.GetBlockCooldown("recover.example.com");
        Assert.True(remaining <= TimeSpan.FromSeconds(2), $"降档后应不超过 2 秒，实际 {remaining.TotalSeconds:F2}s");
        Assert.True(remaining > TimeSpan.FromSeconds(1.5));
    }

    /// <summary>
    /// 冷却结束后域名自动恢复可用，不需要额外报告.
    /// </summary>
    [Fact]
    public async Task ReportBlock_AfterCooldownExpires_DomainIsAvailableAgain()
    {
        var manager = NewManager(baseSeconds: 0.3, maxSeconds: 1, multiplier: 2);

        manager.ReportBlock("expire.example.com");
        Assert.False(await manager.CanProcessAsync("expire.example.com", "default"));

        await Task.Delay(TimeSpan.FromMilliseconds(400));

        Assert.True(await manager.CanProcessAsync("expire.example.com", "default"));
        Assert.Equal(TimeSpan.Zero, manager.GetBlockCooldown("expire.example.com"));
    }

    /// <summary>
    /// 关掉开关后完全退回原来的固定限速行为.
    /// </summary>
    [Fact]
    public async Task ReportBlock_WhenDisabled_KeepsDomainAvailable()
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.FromMilliseconds(10), 2);
        manager.ConfigureBlockBackoff(new BlockBackoffConfig { Enabled = false });

        manager.ReportBlock("disabled.example.com");

        Assert.True(await manager.CanProcessAsync("disabled.example.com", "default"));
        Assert.Equal(TimeSpan.Zero, manager.GetBlockCooldown("disabled.example.com"));
    }

    /// <summary>
    /// 429 交给调度器做域名级退避，而不是只把这一条判失败.
    /// </summary>
    [Fact]
    public async Task ProcessRequest_429_ReportsDomainBlock()
    {
        var scheduler = await RunEngineAsync(new DownloadResult
        {
            Url = "https://blocked.example.com/page",
            IsSuccess = false,
            StatusCode = 429,
            ErrorMessage = "Too Many Requests",
        });

        scheduler.Verify(
            s => s.ReportDomainBlock("blocked.example.com", It.IsAny<string>(), It.IsAny<double?>()),
            Times.Once);
        scheduler.Verify(s => s.ReportDomainSuccess(It.IsAny<string>()), Times.Never);
    }

    /// <summary>
    /// 反爬拦截同样按域名退避处理.
    /// </summary>
    [Fact]
    public async Task ProcessRequest_AntiBotBlock_ReportsDomainBlock()
    {
        var scheduler = await RunEngineAsync(new DownloadResult
        {
            Url = "https://guard.example.com/page",
            IsSuccess = false,
            StatusCode = 403,
            ErrorType = "AntiBot",
            ErrorMessage = "Cloudflare challenge",
        });

        scheduler.Verify(
            s => s.ReportDomainBlock("guard.example.com", It.IsAny<string>(), It.IsAny<double?>()),
            Times.Once);
    }

    /// <summary>
    /// 普通成功页上报成功，用于逐级解除退避.
    /// </summary>
    [Fact]
    public async Task ProcessRequest_Success_ReportsDomainSuccess()
    {
        var scheduler = await RunEngineAsync(new DownloadResult
        {
            Url = "https://ok.example.com/page",
            IsSuccess = true,
            StatusCode = 200,
            Content = "<html><body>正文</body></html>",
        });

        scheduler.Verify(s => s.ReportDomainSuccess("ok.example.com"), Times.Once);
        scheduler.Verify(s => s.ReportDomainBlock(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<double?>()), Times.Never);
    }

    /// <summary>
    /// 主下载器返回 429 时不再走浏览器兜底：换个方式继续打同一域名只会加重限流，
    /// 而且会把"被封"洗成"渲染成功"，让上层看不到封禁信号.
    /// </summary>
    [Fact]
    public async Task HeadlessFallback_WhenPrimaryBlocked_SkipsRenderAndKeeps429()
    {
        var primary = new Mock<IDownloader>();
        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>())).ReturnsAsync(new DownloadResult
        {
            Url = "https://limited.example.com/page",
            IsSuccess = false,
            StatusCode = 429,
            ErrorType = "RateLimited",
            ErrorMessage = "too many requests",
        });

        var fallback = new Mock<IDownloader>();
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://limited.example.com/page", IsSuccess = true, StatusCode = 200, Content = "<html>渲染出来的</html>" });

        var downloader = new HeadlessFallbackDownloader(primary.Object, fallback.Object, minVisibleTextLength: 300);
        var result = await downloader.DownloadAsync(new CrawlRequest { Url = "https://limited.example.com/page" });

        Assert.False(result.IsSuccess);
        Assert.Equal(429, result.StatusCode);
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Never);
    }

    /// <summary>
    /// 站点在 Retry-After 里要的间隔比自己配的冷却长：按站点要求冷却，并如实报告来源.
    /// </summary>
    [Fact]
    public void ReportBlock_ServerRetryAfterLongerThanConfigured_RaisesCooldown()
    {
        var manager = NewManager(baseSeconds: 1, maxSeconds: 600, multiplier: 2);

        var outcome = manager.ReportBlock("limited.example.com", TimeSpan.FromSeconds(4));

        Assert.True(outcome.RaisedByServer);
        Assert.False(outcome.ClampedByMax);
        Assert.Equal(4, outcome.Effective.TotalSeconds, 1);
        Assert.Equal(1, outcome.ConfiguredSeconds, 3);

        var remaining = manager.GetBlockCooldown("limited.example.com");
        Assert.True(remaining > TimeSpan.FromSeconds(3.5), $"应按站点要求冷却 4s，实际 {remaining.TotalSeconds:F2}s");
        Assert.True(remaining <= TimeSpan.FromSeconds(4));
        Assert.False(manager.CanProcessAsync("limited.example.com", "default").Result);
    }

    /// <summary>
    /// 站点要求比自己配的短：仍按配置走，站点声明不能把用户的保守设置放宽.
    /// </summary>
    [Fact]
    public void ReportBlock_ServerRetryAfterShorterThanConfigured_KeepsConfigured()
    {
        var manager = NewManager(baseSeconds: 15, maxSeconds: 600, multiplier: 2);

        var outcome = manager.ReportBlock("careful.example.com", TimeSpan.FromSeconds(4));

        Assert.False(outcome.RaisedByServer);
        Assert.False(outcome.ClampedByMax);
        Assert.Equal(15, outcome.Effective.TotalSeconds, 1);
    }

    /// <summary>
    /// 站点要求超过冷却上限：按上限执行，并且明确标记"被上限压住了"——这是偏差，不能假装遵守了.
    /// </summary>
    [Fact]
    public void ReportBlock_ServerRetryAfterAboveMax_ClampsAndReportsDeviation()
    {
        var manager = NewManager(baseSeconds: 1, maxSeconds: 3, multiplier: 2);

        var outcome = manager.ReportBlock("greedy.example.com", TimeSpan.FromSeconds(3600));

        Assert.True(outcome.RaisedByServer);
        Assert.True(outcome.ClampedByMax);
        Assert.Equal(3, outcome.Effective.TotalSeconds, 1);
        Assert.Equal(3600, outcome.RequestedSeconds!.Value, 1);

        var remaining = manager.GetBlockCooldown("greedy.example.com");
        Assert.True(remaining <= TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// 页面上没写 Retry-After 时行为不变：只按配置算.
    /// </summary>
    [Fact]
    public void ReportBlock_NoRetryAfter_KeepsConfiguredOnly()
    {
        var manager = NewManager(baseSeconds: 2, maxSeconds: 60, multiplier: 2);

        var outcome = manager.ReportBlock("plain.example.com");

        Assert.False(outcome.RaisedByServer);
        Assert.Null(outcome.RequestedSeconds);
        Assert.Equal(2, outcome.Effective.TotalSeconds, 1);
    }

    /// <summary>
    /// 429 带着 Retry-After 时，站点要求的秒数要一路传到调度器.
    /// </summary>
    [Fact]
    public async Task ProcessRequest_429WithRetryAfter_PassesHintToScheduler()
    {
        var scheduler = await RunEngineAsync(new DownloadResult
        {
            Url = "https://limited.example.com/page",
            IsSuccess = false,
            StatusCode = 429,
            ErrorType = "RateLimited",
            ErrorMessage = "Too Many Requests",
            RetryAfterSeconds = 30,
        });

        scheduler.Verify(
            s => s.ReportDomainBlock("limited.example.com", It.IsAny<string>(), 30d),
            Times.Once);
    }

    /// <summary>
    /// 反爬拦截没有 Retry-After：传 null，不能凭空造一个间隔.
    /// </summary>
    [Fact]
    public async Task ProcessRequest_AntiBotWithoutRetryAfter_PassesNullHint()
    {
        var scheduler = await RunEngineAsync(new DownloadResult
        {
            Url = "https://guard2.example.com/page",
            IsSuccess = false,
            StatusCode = 403,
            ErrorType = "AntiBot",
            ErrorMessage = "Cloudflare challenge",
        });

        scheduler.Verify(
            s => s.ReportDomainBlock("guard2.example.com", It.IsAny<string>(), It.Is<double?>(v => !v.HasValue)),
            Times.Once);
    }

    /// <summary>
    /// 构造一个已配置退避参数的限速管理器.
    /// </summary>
    /// <param name="baseSeconds">基础冷却秒数.</param>
    /// <param name="maxSeconds">冷却上限秒数.</param>
    /// <param name="multiplier">增长倍数.</param>
    /// <param name="recoverAfterSuccesses">降档所需成功次数.</param>
    /// <returns>限速管理器.</returns>
    private static SimpleDomainDelayManager NewManager(
        double baseSeconds,
        double maxSeconds,
        double multiplier,
        int recoverAfterSuccesses = 3)
    {
        var manager = new SimpleDomainDelayManager();
        manager.Configure(TimeSpan.FromMilliseconds(10), 2);
        manager.ConfigureBlockBackoff(new BlockBackoffConfig
        {
            Enabled = true,
            BaseCooldownSeconds = baseSeconds,
            MaxCooldownSeconds = maxSeconds,
            Multiplier = multiplier,
            RecoverAfterSuccesses = recoverAfterSuccesses,
        });

        return manager;
    }

    /// <summary>
    /// 让引擎处理一条 URL 并返回调度器 mock，便于断言上报行为.
    /// </summary>
    /// <param name="downloadResult">下载器返回结果.</param>
    /// <returns>调度器 mock.</returns>
    private static async Task<Mock<IScheduler>> RunEngineAsync(DownloadResult downloadResult)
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
        scheduler.Setup(s => s.FailAsync(It.IsAny<CrawlRequest>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync(false);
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

        var storage = new Mock<IStorageProvider>();
        storage.Setup(s => s.SaveAsync(It.IsAny<CrawlResult>())).Returns(Task.CompletedTask);

        await using var engine = new CrawlerEngine(
            scheduler.Object,
            downloader.Object,
            parser.Object,
            storage.Object,
            new Mock<ILogger<CrawlerEngine>>().Object);

        await engine.StartAsync(1);

        // 等到调度器收到第一条上报（成功或失败），再收尾
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var reached = scheduler.Invocations.Any(i =>
                i.Method.Name is nameof(IScheduler.ReportDomainBlock) or nameof(IScheduler.ReportDomainSuccess) or nameof(IScheduler.FailAsync));
            if (reached)
            {
                break;
            }

            await Task.Delay(50);
        }

        await engine.StopAsync(false);
        return scheduler;
    }
}