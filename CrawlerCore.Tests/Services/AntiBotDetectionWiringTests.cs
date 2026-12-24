using System.Net.Http;
using System.Text;
using CrawlerFramework.CrawlerCore.AntiBot;
using CrawlerFramework.CrawlerCore.Tests.Downloader;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerInterFaces.Interfaces.AntiBot;
using CrawlerFramework.CrawlerInterFaces.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Services;

/// <summary>
/// 反爬检测接线：判据原来读 DI 那份 config（appsettings 的 <c>AntiBot:EnableDetection</c>），
/// 请求体写 <c>enableAntiBotDetection</c> 既不生效也不报错。
/// </summary>
public sealed class AntiBotDetectionWiringTests : IDisposable
{
    private const string PageHtml =
        "<html><body><h1>blocked page pretending to be content</h1>"
        + "<p>这是一段足够长的正文，用来让下载判为成功，从而走到反爬检测那一步。</p></body></html>";

    private readonly string blobRoot = Path.Combine(
        Path.GetTempPath(), "crawler-antibot-tests", Guid.NewGuid().ToString("N"));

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

    [Fact]
    public void ApplyAntiBotDetection_Silent_KeepsConfigValue()
    {
        var (downloader, _) = this.CreateDownloader(configuredEnabled: true);

        downloader.ApplyAntiBotDetection(new RunAntiBotOptions());

        // 没表态就一点不动：这是"缺省 false 不能顶掉 appsettings 的 true"那条约束的判据
        Assert.Null(downloader.RunAntiBotDetectionForTest);
        Assert.True(downloader.EffectiveAntiBotDetection);
    }

    [Fact]
    public void ApplyAntiBotDetection_True_TurnsOn()
    {
        var (downloader, _) = this.CreateDownloader(configuredEnabled: false);

        downloader.ApplyAntiBotDetection(new RunAntiBotOptions(true));

        Assert.True(downloader.EffectiveAntiBotDetection);
    }

    [Fact]
    public void ApplyAntiBotDetection_False_TurnsOff()
    {
        var (downloader, _) = this.CreateDownloader(configuredEnabled: true);

        downloader.ApplyAntiBotDetection(new RunAntiBotOptions(false));

        Assert.False(downloader.EffectiveAntiBotDetection);
    }

    [Fact]
    public async Task Download_ReportsAntiBotFailure_WhenThisRunEnabledIt()
    {
        await using var server = new MiniHttpServer(Encoding.UTF8.GetBytes(PageHtml), "text/html");
        var (downloader, _) = this.CreateDownloader(configuredEnabled: false);
        downloader.ApplyAntiBotDetection(new RunAntiBotOptions(true));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        // 站点返回 200 但内容是被拦的页面：开关打开时必须识别成 AntiBot，不能当正常正文入库
        Assert.False(result.IsSuccess);
        Assert.Equal("AntiBot", result.ErrorType);
        Assert.Contains("脚本化封禁", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_KeepsAntiBotClassification_WhenAutoRecoverRetryExhaustsBudget()
    {
        // Monitor 里注入了 IErrorHandlingService，AntiBot 属于"可自动恢复"，
        // 于是反爬拦截会先走一次重试；重试预算用尽后必须仍是 AntiBot + 403，
        // 否则兜底层 IsBlockedResult 认不出来，会拿浏览器再撞一次同一堵墙（实测就是这么发生的）。
        await using var server = new MiniHttpServer(Encoding.UTF8.GetBytes(PageHtml), "text/html");
        var (downloader, _) = this.CreateDownloader(configuredEnabled: false, withErrorHandlingService: true);
        downloader.ApplyAntiBotDetection(new RunAntiBotOptions(true));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal("AntiBot", result.ErrorType);
        Assert.Equal(403, result.StatusCode);
    }

    [Fact]
    public async Task Download_SkipsAntiBotCheck_WhenThisRunDisabledIt()
    {
        await using var server = new MiniHttpServer(Encoding.UTF8.GetBytes(PageHtml), "text/html");
        var (downloader, _) = this.CreateDownloader(configuredEnabled: true);
        downloader.ApplyAntiBotDetection(new RunAntiBotOptions(false));

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        // 同一个站点、同一个检测器：只因为本轮明确关掉，就必须正常成功
        Assert.True(result.IsSuccess);
        Assert.Contains("pretending to be content", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void HeadlessFallbackDownloader_ForwardsAntiBotDetection()
    {
        var primary = new RecordingDownloader();
        var fallback = new RecordingDownloader();

        var shell = new CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader(
            primary,
            fallback,
            NullLogger<CrawlerFramework.CrawlerDownloader.Headless.HeadlessFallbackDownloader>.Instance);

        shell.ApplyAntiBotDetection(new RunAntiBotOptions(true));

        Assert.NotNull(primary.LastOptions);
        Assert.NotNull(fallback.LastOptions);
        Assert.True(primary.LastOptions!.Enabled);
    }

    private (AdvancedDownloader Downloader, AdvancedCrawlConfiguration Config) CreateDownloader(
        bool configuredEnabled,
        bool withErrorHandlingService = false)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = configuredEnabled,
            MaxConcurrentTasks = 2,
        };

        var antiBot = new AntiBotDetectionService(
            NullLogger<AntiBotDetectionService>.Instance,
            [new AlwaysBlockedDetector()]);

        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 2),
            new RotatingUserAgentService(null),
            new ProxyManager(null),
            antiBotService: antiBot,
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 2),
            errorHandlingService: withErrorHandlingService
                ? new CrawlerFramework.CrawlerCore.ErrorHandling.ErrorHandlingService(
                    NullLogger<CrawlerFramework.CrawlerCore.ErrorHandling.ErrorHandlingService>.Instance)
                : null);

        config.RetryPolicy.MaxRetries = 0;
        downloader.Timeout = TimeSpan.FromSeconds(10);
        return (downloader, config);
    }

    /// <summary>
    /// 恒定报"被封"的检测器：判据只关心"有没有跑检测"，不关心检测器本身准不准.
    /// </summary>
    private sealed class AlwaysBlockedDetector : IAntiBotDetector
    {
        public Task<AntiBotDetectionResult> DetectAsync(HttpResponseMessage response, string htmlContent)
            => Task.FromResult(new AntiBotDetectionResult
            {
                IsBlocked = true,
                BlockReason = "脚本化封禁（测试用检测器）",
            });
    }

    private sealed class RecordingDownloader : IDownloader, IAntiBotDetectionSink
    {
        public RunAntiBotOptions? LastOptions { get; private set; }

        public int ConcurrentRequests { get; set; } = 1;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        public void ApplyAntiBotDetection(RunAntiBotOptions options) => this.LastOptions = options;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task<DownloadResult> DownloadAsync(CrawlRequest request)
            => Task.FromResult(new DownloadResult { Url = request.Url, IsSuccess = false });

        public Task ShutdownAsync() => Task.CompletedTask;
    }
}
