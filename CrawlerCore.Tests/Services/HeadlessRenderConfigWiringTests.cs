// CrawlerCore.Tests/Services/HeadlessRenderConfigWiringTests.cs
namespace CrawlerFramework.CrawlerCore.Tests.Services;

using System.Text.Json;
using CrawlerFramework.CrawlerDownloader.Headless;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Moq;
using Xunit;

/// <summary>
/// 请求体里 enableJavascript / javascriptWaitForSelectors / javascriptTimeoutSeconds
/// 三个字段的接线测试：这三个字段以前只在审计表的 Ignored 里，改请求体不生效。
/// </summary>
public class HeadlessRenderConfigWiringTests
{
    private const string ShellHtml = "<html><body><div id=\"app\"></div></body></html>";

    private static CrawlRequest CreateRequest() => new()
    {
        Url = "https://example.com/dynamic",
        Depth = 0,
        MaxRetries = 0,
    };

    private static Mock<IDownloader> ShellPrimary()
    {
        var primary = new Mock<IDownloader>();
        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "https://example.com/dynamic",
                IsSuccess = true,
                StatusCode = 200,
                Content = ShellHtml,
                ContentType = "text/html",
            });
        return primary;
    }

    [Fact]
    public void Json_MissingEnableJavascript_StaysNull()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            """{"seedUrls":["https://example.com/"]}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(config);

        // null = 请求体没表态，不能替用户把运维配好的兜底渲染关掉
        Assert.Null(config!.EnableJavascript);
    }

    [Fact]
    public void Json_ExplicitFalse_StaysFalse()
    {
        var config = JsonSerializer.Deserialize<AdvancedCrawlConfiguration>(
            """{"seedUrls":["https://example.com/"],"enableJavascript":false}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.False(config!.EnableJavascript);
    }

    [Fact]
    public async Task ApplyHeadlessOptions_Disabled_DoesNotStartBrowser()
    {
        var primary = ShellPrimary();
        var fallback = new Mock<IDownloader>();
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { IsSuccess = true, Content = "<html><body>rendered</body></html>" });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        decorator.ApplyHeadlessOptions(new RunHeadlessOptions(false, [], 0));

        var result = await decorator.DownloadAsync(CreateRequest());

        // 明确关掉就不许起浏览器：一条 fallback 调用都不该有
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Never);
        Assert.Equal(ShellHtml, result.Content);
    }

    [Fact]
    public async Task ApplyHeadlessOptions_Disabled_MarksShellOnly()
    {
        var primary = ShellPrimary();
        var fallback = new Mock<IDownloader>();
        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        decorator.ApplyHeadlessOptions(new RunHeadlessOptions(false, [], 0));

        var result = await decorator.DownloadAsync(CreateRequest());

        // 关掉渲染不等于"这页没问题"：SPA 空壳必须记账，否则一堆空内容会被算成成功
        Assert.Equal(ContentQuality.ShellOnly, result.ContentQuality);
    }

    [Fact]
    public async Task ApplyHeadlessOptions_Null_StillFallsBack()
    {
        var primary = ShellPrimary();
        var fallback = new Mock<IDownloader>();
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "https://example.com/dynamic",
                IsSuccess = true,
                StatusCode = 200,
                Content = "<html><body>" + new string('x', 500) + "</body></html>",
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        decorator.ApplyHeadlessOptions(new RunHeadlessOptions(null, [], 0));

        var result = await decorator.DownloadAsync(CreateRequest());

        // 没表态 = 沿用当前策略，兜底照旧
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Once);
        Assert.Contains("xxxx", result.Content);
    }

    [Fact]
    public void ApplyHeadlessOptions_DisabledForwardedToFallbackSink()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();
        var fallbackSink = fallback.As<IHeadlessRenderSink>();

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var options = new RunHeadlessOptions(false, ["#app-ready", ".content"], 7);
        decorator.ApplyHeadlessOptions(options);

        // 壳这一层不渲染，选择器与上限必须继续往真正的渲染器走
        fallbackSink.Verify(s => s.ApplyHeadlessOptions(
            It.Is<RunHeadlessOptions>(o => o.Enabled == false
                && o.TimeoutSeconds == 7
                && o.WaitForSelectors.Count == 2)),
            Times.Once);
    }

    [Fact]
    public async Task ApplyHeadlessOptions_TimeoutTightensOuterDeadline()
    {
        var primary = ShellPrimary();
        var fallback = new Mock<IDownloader>();

        // 兜底永远不返回：只有外壳自带的 deadline 能结束这一页
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Returns<CrawlRequest>(async req =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), req.CancellationToken ?? CancellationToken.None);
                return new DownloadResult { IsSuccess = true, Content = "<html><body>late</body></html>" };
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object)
        {
            FallbackTimeout = TimeSpan.FromSeconds(45),
            QuarantineThreshold = 0,
        };
        decorator.ApplyHeadlessOptions(new RunHeadlessOptions(true, [], 1));

        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await decorator.DownloadAsync(CreateRequest());
        started.Stop();

        // 请求体给 1 秒，就不能等满外层 45 秒；4 秒是给 CI 的余量
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(4), $"兜底上限没有收紧：{started.Elapsed}");
        Assert.NotNull(result);
    }

    [Fact]
    public void Audit_ListsJavascriptFieldsAsApplied()
    {
        Assert.Contains(nameof(AdvancedCrawlConfiguration.EnableJavascript), RunConfigAudit.Applied);
        Assert.Contains(nameof(AdvancedCrawlConfiguration.JavascriptWaitForSelectors), RunConfigAudit.Applied);
        Assert.Contains(nameof(AdvancedCrawlConfiguration.JavascriptTimeoutSeconds), RunConfigAudit.Applied);
        Assert.DoesNotContain(nameof(AdvancedCrawlConfiguration.EnableJavascript), RunConfigAudit.Ignored);
    }
}
