using CrawlerFramework.CrawlerDownloader.Headless;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

public class HeadlessRenderPolicyTests
{
    [Fact]
    public void ShouldRender_NullResult_ReturnsTrue()
    {
        Assert.True(HeadlessRenderPolicy.ShouldRender(null));
    }

    [Fact]
    public void ResolveFinalUrl_RendersAfterRedirect_UsesHttpFinalUrl()
    {
        // 直连那轮跟随 302 后落在 /b/，渲染成功时这条落地地址要继承下来：
        // 否则 FinalUrl 为空，解析层退回 /a，/b/ 下的相对链接就会拼错前缀
        var finalUrl = HeadlessRenderPolicy.ResolveFinalUrl("http://127.0.0.1/b/", "http://127.0.0.1/a");

        Assert.Equal("http://127.0.0.1/b/", finalUrl);
    }

    [Fact]
    public void ResolveFinalUrl_NoRedirect_KeepsRequestUrl()
    {
        // 直连没有跳转时 FinalUrl 与请求地址相同，继承结果不变
        var finalUrl = HeadlessRenderPolicy.ResolveFinalUrl("http://127.0.0.1/a", "http://127.0.0.1/a");

        Assert.Equal("http://127.0.0.1/a", finalUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ResolveFinalUrl_NoHttpResult_FallsBackToRequestUrl(string? httpFinalUrl)
    {
        // 主下载没拿到结果（直接起浏览器）时，请求地址是唯一已知的地址
        var finalUrl = HeadlessRenderPolicy.ResolveFinalUrl(httpFinalUrl, "http://127.0.0.1/a");

        Assert.Equal("http://127.0.0.1/a", finalUrl);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_ExactHost_Wins()
    {
        var byDomain = new Dictionary<string, int> { ["example.com"] = 200, ["www.example.com"] = 300 };

        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            "https://www.example.com/a", 60, byDomain);

        Assert.Equal(300, threshold);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_ParentDomain_AppliesToSubdomain()
    {
        // 按站点配 example.com 就该管住它所有子域，否则 www 前缀会让配置形同虚设
        var byDomain = new Dictionary<string, int> { ["example.com"] = 300 };

        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            "https://www.example.com/a", 60, byDomain);

        Assert.Equal(300, threshold);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_SuffixWithoutLabelBoundary_DoesNotMatch()
    {
        // notexample.com 与 example.com 是两个站，后缀匹配必须带点边界
        var byDomain = new Dictionary<string, int> { ["example.com"] = 300 };

        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            "https://notexample.com/a", 60, byDomain);

        Assert.Equal(60, threshold);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_LongestParentWins()
    {
        var byDomain = new Dictionary<string, int> { ["com"] = 100, ["example.com"] = 200 };

        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            "https://www.example.com/a", 60, byDomain);

        Assert.Equal(200, threshold);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_KeyWithLeadingDotAndMixedCase_StillMatches()
    {
        var byDomain = new Dictionary<string, int> { [".Example.com"] = 300 };

        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            "https://www.example.com/a", 60, byDomain);

        Assert.Equal(300, threshold);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_ZeroOverride_TurnsFallbackOffForThatSite()
    {
        // 0 是合法值：该站任何可见文字都不算壳页，等于关掉它的浏览器兜底
        var byDomain = new Dictionary<string, int> { ["static.example.com"] = 0 };

        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            "https://static.example.com/a", 60, byDomain);

        Assert.Equal(0, threshold);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_NoMatch_FallsBackToGlobal()
    {
        var byDomain = new Dictionary<string, int> { ["other.com"] = 300 };

        var threshold = HeadlessRenderPolicy.ResolveMinVisibleTextLength(
            "https://www.example.com/a", 60, byDomain);

        Assert.Equal(60, threshold);
    }

    [Fact]
    public void ResolveMinVisibleTextLength_EmptyMapOrBadUrl_FallsBackToGlobal()
    {
        Assert.Equal(60, HeadlessRenderPolicy.ResolveMinVisibleTextLength("https://a.com/x", 60, null));
        Assert.Equal(60, HeadlessRenderPolicy.ResolveMinVisibleTextLength("https://a.com/x", 60, new Dictionary<string, int>()));
        Assert.Equal(60, HeadlessRenderPolicy.ResolveMinVisibleTextLength("/relative/path", 60, new Dictionary<string, int> { ["a.com"] = 300 }));
        Assert.Equal(60, HeadlessRenderPolicy.ResolveMinVisibleTextLength(null, 60, new Dictionary<string, int> { ["a.com"] = 300 }));
    }

    [Fact]
    public void ShouldRender_FailedResult_ReturnsTrue()
    {
        var result = new DownloadResult { IsSuccess = false, Content = string.Empty };
        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_ShortPage_ReturnsTrue()
    {
        var result = new DownloadResult
        {
            IsSuccess = true,
            Content = "<html><body><div id=\"app\"></div></body></html>",
        };

        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_RichServerRenderedPage_ReturnsFalse()
    {
        var body = new string('x', 3000);
        var result = new DownloadResult
        {
            IsSuccess = true,
            Content = $"<html><body><article>{body}</article></body></html>",
        };

        Assert.False(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_EmptyRootWithoutHydrationData_ReturnsTrue()
    {
        var padding = new string('y', 2200);
        var result = new DownloadResult
        {
            IsSuccess = true,
            Content = $"<html><body><div id=\"root\"></div><!--{padding}--></body></html>",
        };

        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_EmptyRootWithNextData_ReturnsFalse()
    {
        var padding = new string('z', 2200);
        var result = new DownloadResult
        {
            IsSuccess = true,
            Content = $"<html><body><div id=\"root\"></div><script id=\"__NEXT_DATA__\">{padding}</script></body></html>",
        };

        Assert.False(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_ExplicitNoScriptHint_ReturnsTrue()
    {
        var padding = new string('n', 2200);
        var result = new DownloadResult
        {
            IsSuccess = true,
            Content = $"<html><body><p>Please enable JavaScript to continue.</p>{padding}</body></html>",
        };

        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(400)]
    [InlineData(422)]
    public void ShouldRender_MissingResource_ReturnsFalse(int statusCode)
    {
        var result = new DownloadResult
        {
            IsSuccess = false,
            StatusCode = statusCode,
            Content = string.Empty,
        };

        Assert.False(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public void ShouldRender_BlockedOrThrottled_ReturnsTrue(int statusCode)
    {
        var result = new DownloadResult
        {
            IsSuccess = false,
            StatusCode = statusCode,
            Content = string.Empty,
        };

        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_CompleteSmallStaticPage_ReturnsFalse()
    {
        // 回归：example.com 是 577 字节的完整静态页（可见文字约 160 字），
        // 旧的"HTML < 2048 就当壳页"规则会让它每次抓取都白起一次浏览器（实测 20~27s/页）
        const string html = "<!doctype html><html lang=en><head><meta charset=utf-8>"
            + "<title>Example Domain</title><style>html{color-scheme:light dark}</style></head>"
            + "<body><p>This domain is for use in documentation examples without needing permission. "
            + "This is not a service; avoid relying on it for testing and monitoring purposes.</p>"
            + "<script src=/s.js></script></body></html>";

        var result = new DownloadResult { IsSuccess = true, StatusCode = 200, Content = html };

        Assert.True(html.Length < 1024);
        Assert.True(HeadlessRenderPolicy.VisibleTextLength(html) > HeadlessRenderPolicy.DefaultMinVisibleTextLength);
        Assert.False(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_EmptyRootWithAttributes_ReturnsTrue()
    {
        // 挂载节点常带 class/data 等属性，旧实现按精确串匹配（<div id="root"></div>）会漏掉
        var result = new DownloadResult
        {
            IsSuccess = true,
            StatusCode = 200,
            Content = "<html><body><div class=\"app\" id=\"root\" data-version=\"2\">   </div><script src=/bundle.js></script></body></html>",
        };

        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_TextlessPageWithoutKnownRootMarker_ReturnsTrue()
    {
        var result = new DownloadResult
        {
            IsSuccess = true,
            StatusCode = 200,
            Content = "<html><body><div class=\"mount-point\"></div><script src=/static/js/main.8f2c.js></script></body></html>",
        };

        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_TextInsideScriptsDoesNotCount()
    {
        var filler = new string('文', 5000);
        var result = new DownloadResult
        {
            IsSuccess = true,
            StatusCode = 200,
            Content = $"<html><body><div class=\"mount-point\"></div><script>window.__DATA__ = \"{filler}\";</script></body></html>",
        };

        Assert.Equal(0, HeadlessRenderPolicy.VisibleTextLength(result.Content));
        Assert.True(HeadlessRenderPolicy.ShouldRender(result));
    }

    [Fact]
    public void ShouldRender_ThresholdIsConfigurable()
    {
        var result = new DownloadResult
        {
            IsSuccess = true,
            StatusCode = 200,
            Content = "<html><body><p>" + new string('a', 160) + "</p></body></html>",
        };

        Assert.False(HeadlessRenderPolicy.ShouldRender(result));
        Assert.True(HeadlessRenderPolicy.ShouldRender(result, minVisibleTextLength: 200));
    }

    [Fact]
    public void VisibleTextLength_IgnoresMarkupScriptsStylesAndComments()
    {
        const string html = "<html><head><style>body{color:red}</style></head><body>"
            + "<!-- 注释不算 --><h1>标题</h1><p>正文内容</p><script>var x = 1;</script></body></html>";

        Assert.Equal("标题 正文内容".Length, HeadlessRenderPolicy.VisibleTextLength(html));
    }
}

public class HeadlessServiceCollectionExtensionsTests
{
    [Fact]
    public void AddHeadlessFallback_WrapsExistingDownloader()
    {
        var primary = new Mock<IDownloader>();
        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { IsSuccess = true, Content = string.Empty, StatusCode = 200 });

        var services = new ServiceCollection();
        services.AddSingleton(primary.Object);
        services.AddHeadlessFallback();

        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<IDownloader>();

        Assert.IsType<HeadlessFallbackDownloader>(resolved);
        Assert.Same(resolved, provider.GetRequiredService<IDownloader>());
        Assert.NotNull(provider.GetRequiredService<HeadlessDownloader>());
    }

    [Fact]
    public async Task AddHeadlessFallback_ResolvedDownloader_StillCallsOriginalFirst()
    {
        var primary = new Mock<IDownloader>();
        var richHtml = "<html><body>" + new string('p', 3000) + "</body></html>";

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { IsSuccess = true, Content = richHtml, StatusCode = 200 });

        var services = new ServiceCollection();
        services.AddSingleton(primary.Object);
        services.AddHeadlessFallback();

        using var provider = services.BuildServiceProvider();
        var downloader = provider.GetRequiredService<IDownloader>();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = "https://example.com/list" });

        Assert.Equal(richHtml, result.Content);
        primary.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Once);
    }

    [Fact]
    public void AddHeadlessFallback_WithoutDownloader_Throws()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddHeadlessFallback());
    }
}

public class HeadlessFallbackDownloaderTests
{
    private static CrawlRequest CreateRequest() => new()
    {
        Url = "https://example.com/dynamic",
        Depth = 0,
        MaxRetries = 0,
    };

    [Fact]
    public async Task DownloadAsync_ServerRenderedContent_DoesNotUseFallback()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();
        var richHtml = "<html><body>" + new string('a', 3000) + "</body></html>";

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = richHtml, StatusCode = 200 });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        Assert.Equal(richHtml, result.Content);
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Never);
    }

    [Fact]
    public async Task DownloadAsync_EmptyHttpContent_FallsBackToHeadless()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        // 模拟直连只拿到壳页面：状态 200 但内容为空
        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = string.Empty, StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "https://example.com/dynamic",
                IsSuccess = true,
                StatusCode = 200,
                Content = "<html><body><div id=\"app\">rendered by headless</div></body></html>",
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        Assert.Contains("rendered by headless", result.Content);
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Once);
    }

    [Fact]
    public void RequestTimeout_ForwardsToWrappedDownloaders()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();
        var primarySink = primary.As<IRequestTimeoutSink>();
        var fallbackSink = fallback.As<IRequestTimeoutSink>();

        // Moq 默认属性不存值：不 SetupAllProperties 的话回读永远是 0，只能验"有没有人设过"
        primarySink.SetupAllProperties();
        fallbackSink.SetupAllProperties();

        var budget = TimeSpan.FromSeconds(2);
        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object)
        {
            RequestTimeout = budget,
        };

        // 壳上写了没用：真正发请求的是被包着的那个下载器
        primarySink.VerifySet(s => s.RequestTimeout = It.IsAny<TimeSpan>(), Times.Once);
        fallbackSink.VerifySet(s => s.RequestTimeout = It.IsAny<TimeSpan>(), Times.Once);
        Assert.Equal(budget, primarySink.Object.RequestTimeout);
        Assert.Equal(budget, decorator.RequestTimeout);
    }

    [Theory]
    [InlineData("Timeout", "All retry attempts failed. Last error: HTTP error")]
    [InlineData("", "All retry attempts failed. Last error: 请求超时：2s 内没有收到响应头")]
    public async Task DownloadAsync_PrimaryTimedOut_SkipsHeadlessFallback(string errorType, string message)
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "https://example.com/dynamic",
                IsSuccess = false,
                ErrorType = errorType,
                ErrorMessage = message,
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        // 预算到点就该失败：拿浏览器再试一遍等于把 2 秒放大成 2 秒 + 一次渲染
        Assert.False(result.IsSuccess);
        Assert.Equal(message, result.ErrorMessage);
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Never);
    }

    [Fact]
    public async Task DownloadAsync_PrimaryFailedForOtherReason_StillFallsBack()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "https://example.com/dynamic",
                IsSuccess = false,
                ErrorMessage = "All retry attempts failed. Last error: 连接被重置",
            });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                Url = "https://example.com/dynamic",
                IsSuccess = true,
                StatusCode = 200,
                Content = "<html><body>rendered by headless</body></html>",
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        // 只有"预算用完"才跳过兜底，普通失败仍旧要试浏览器
        Assert.True(result.IsSuccess);
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Once);
    }

    [Fact]
    public async Task DownloadAsync_HeadlessFailure_KeepsOriginalHttpResult()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { IsSuccess = false, ErrorType = "HeadlessRender", ErrorMessage = "timeout" });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("<html></html>", result.Content);
    }

    [Fact]
    public async Task DownloadAsync_HeadlessThrows_ReturnsOriginalHttpResult()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        // 浏览器未安装/启动失败时不能把异常抛给抓取链路
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ThrowsAsync(new InvalidOperationException("Playwright 浏览器启动失败"));

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("<html></html>", result.Content);
    }

    [Fact]
    public async Task DownloadAsync_HeadlessFailedButCapturedApis_KeepsCapturedResponses()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                IsSuccess = false,
                ErrorType = "HeadlessRender",
                ErrorMessage = "timeout",
                ApiResponses =
                [
                    new CapturedApiResponse
                    {
                        Url = "https://example.com/api/list",
                        StatusCode = 200,
                        ContentType = "application/json",
                        Body = "{\"total\":3}",
                        OriginalLength = 11,
                    },
                ],
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        Assert.Equal("<html></html>", result.Content);
        Assert.Single(result.ApiResponses);
        Assert.Equal("https://example.com/api/list", result.ApiResponses[0].Url);
    }

    [Fact]
    public async Task DownloadAsync_HeadlessFailure_MarksShellOnly()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html><div id=\"app\"></div></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { IsSuccess = false, ErrorType = "HeadlessInit", ErrorMessage = "browser missing" });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        // HTTP 成功但没渲染出来：内容只是壳，必须打标，否则统计里全是“成功”
        Assert.Equal(CrawlerFramework.CrawlerEntity.Enums.ContentQuality.ShellOnly, result.ContentQuality);
    }

    [Fact]
    public async Task DownloadAsync_HeadlessSuccess_StaysNormal()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                IsSuccess = true,
                StatusCode = 200,
                Content = "<html><body><div id=\"app\">rendered</div></body></html>",
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        Assert.Equal(CrawlerFramework.CrawlerEntity.Enums.ContentQuality.Normal, result.ContentQuality);
    }

    [Fact]
    public async Task DownloadAsync_ShellButCapturedApis_StaysNormal()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                IsSuccess = false,
                ErrorType = "HeadlessRender",
                ApiResponses = [new CapturedApiResponse { Url = "https://example.com/api", StatusCode = 200, Body = "{}" }],
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);
        var result = await decorator.DownloadAsync(CreateRequest());

        // 抓到了接口数据，就有可用内容，不该算空壳
        Assert.Equal(CrawlerFramework.CrawlerEntity.Enums.ContentQuality.Normal, result.ContentQuality);
        Assert.Single(result.ApiResponses);
    }

    [Fact]
    public async Task DownloadAsync_FallbackHangs_TimesOutAndKeepsHttpResult()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        // 直连只拿到 312 字符的静态小页（实测 example.com 就是这个量级），判定为壳页面
        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/", IsSuccess = true, Content = "<html><body>hi</body></html>", StatusCode = 200 });

        // 浏览器通路卡死：任务永不完成（复现 Playwright 首次启动时 CreateAsync/LaunchAsync 不返回）
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Returns(new TaskCompletionSource<DownloadResult>().Task);

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object)
        {
            FallbackTimeout = TimeSpan.FromMilliseconds(200),
            QuarantineThreshold = 100,
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await decorator.DownloadAsync(CreateRequest());
        stopwatch.Stop();

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("<html><body>hi</body></html>", result.Content);
        Assert.Equal(CrawlerFramework.CrawlerEntity.Enums.ContentQuality.ShellOnly, result.ContentQuality);

        // 关键：不能把抓取线程永久留在浏览器上
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"耗时 {stopwatch.Elapsed} 超过上限");
    }

    [Fact]
    public async Task DownloadAsync_SynchronousBlockingFallback_StillRespectsDeadline()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html><div id=\"app\"></div></html>", StatusCode = 200 });

        // 模拟 Playwright 首次拉起驱动：DownloadAsync 在交出 Task 之前就同步阻塞（实测 14s）
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Returns(() =>
            {
                Thread.Sleep(600);
                return Task.FromResult(new DownloadResult { IsSuccess = true, StatusCode = 200, Content = "<html><body>late</body></html>" });
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object)
        {
            FallbackTimeout = TimeSpan.FromMilliseconds(80),
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await decorator.DownloadAsync(CreateRequest());
        stopwatch.Stop();

        // 墙钟上限必须罩住同步前缀：否则"2s 上限"会真的跑 16s（现场日志）
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500), $"耗时 {stopwatch.Elapsed} 超过上限");
        Assert.Equal(CrawlerFramework.CrawlerEntity.Enums.ContentQuality.ShellOnly, result.ContentQuality);
    }

    [Fact]
    public async Task DownloadAsync_ConsecutiveTimeouts_QuarantinesFallback()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Returns(new TaskCompletionSource<DownloadResult>().Task);

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object)
        {
            FallbackTimeout = TimeSpan.FromMilliseconds(100),
            QuarantineThreshold = 2,
            QuarantineDuration = TimeSpan.FromMinutes(5),
        };

        await decorator.DownloadAsync(CreateRequest());
        await decorator.DownloadAsync(CreateRequest());

        // 第三次不该再进浏览器：坏掉的通路不能每页都白等一个超时
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var third = await decorator.DownloadAsync(CreateRequest());
        stopwatch.Stop();

        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Exactly(2));
        Assert.Equal("<html></html>", third.Content);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500), "隔离期间应立刻返回");
    }

    [Fact]
    public async Task DownloadAsync_QuarantineExpired_TriesFallbackAgain()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Returns(new TaskCompletionSource<DownloadResult>().Task);

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object)
        {
            FallbackTimeout = TimeSpan.FromMilliseconds(100),
            QuarantineThreshold = 2,
            QuarantineDuration = TimeSpan.Zero,
        };

        await decorator.DownloadAsync(CreateRequest());
        await decorator.DownloadAsync(CreateRequest());
        await decorator.DownloadAsync(CreateRequest());

        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Exactly(3));
    }

    [Fact]
    public async Task DownloadAsync_TimeoutThenSuccess_ResetsCounter()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html></html>", StatusCode = 200 });

        var calls = 0;
        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .Returns(() =>
            {
                calls++;

                // 第 1、3 次卡死，第 2 次成功：带"成功即清零"的话第 3 次之后还不该隔离
                return calls == 2
                    ? Task.FromResult(new DownloadResult { IsSuccess = true, StatusCode = 200, Content = "<html><body>rendered</body></html>" })
                    : new TaskCompletionSource<DownloadResult>().Task;
            });

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object)
        {
            FallbackTimeout = TimeSpan.FromMilliseconds(100),
            QuarantineThreshold = 2,
            QuarantineDuration = TimeSpan.FromMinutes(5),
        };

        await decorator.DownloadAsync(CreateRequest());
        await decorator.DownloadAsync(CreateRequest());
        await decorator.DownloadAsync(CreateRequest());
        await decorator.DownloadAsync(CreateRequest());

        // 4 次里第 2 次成功清零，第 3、4 次才是"连续两次"：第 4 次照常进浏览器、结束后才隔离，
        // 所以真正进入浏览器的是 4 次；若没清零，第 3 次就该被隔离、只会有 3 次
        fallback.Verify(d => d.DownloadAsync(It.IsAny<CrawlRequest>()), Times.Exactly(4));
    }

    [Fact]
    public async Task DownloadAsync_ShellOnly_RecordsPerHostDiagnostics()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html><div id=\"app\"></div></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { IsSuccess = false, ErrorType = "HeadlessInit", ErrorMessage = "browser missing" });

        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();
        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object) { Diagnostics = diagnostics };

        await decorator.DownloadAsync(CreateRequest());

        var snapshot = diagnostics.Snapshot();
        // 打标和"记哪一笔"必须是同一件事：只有 shellOnlyPages 一个全局数字时，
        // 想调 minVisibleTextLength 根本不知道是哪个站在出壳页
        Assert.Equal(1, snapshot.Total);
        var host = Assert.Single(snapshot.Hosts);
        Assert.Equal("example.com", host.Host);
        Assert.Equal(1, host.Count);
        Assert.Equal(0, host.LastVisibleTextChars);
        Assert.Equal("<html><div id=\"app\"></div></html>".Length, host.LastHtmlChars);
    }

    [Fact]
    public async Task DownloadAsync_ShellButCapturedApis_DoesNotRecord()
    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        primary.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult { Url = "https://example.com/dynamic", IsSuccess = true, Content = "<html><div id=\"app\"></div></html>", StatusCode = 200 });

        fallback.Setup(d => d.DownloadAsync(It.IsAny<CrawlRequest>()))
            .ReturnsAsync(new DownloadResult
            {
                IsSuccess = false,
                ErrorType = "HeadlessRender",
                ApiResponses = [new CapturedApiResponse { Url = "https://example.com/api", StatusCode = 200, Body = "{}" }],
            });

        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();
        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object) { Diagnostics = diagnostics };

        await decorator.DownloadAsync(CreateRequest());

        // 抓到 XHR 就不算壳：诊断口径必须与 ContentQuality 一致，否则会让人把好站调错
        Assert.Equal(0, diagnostics.Snapshot().Total);
    }

    [Fact]
    public async Task Lifecycle_InitializesPrimaryAndShutdownsBoth()    {
        var primary = new Mock<IDownloader>();
        var fallback = new Mock<IDownloader>();

        var decorator = new HeadlessFallbackDownloader(primary.Object, fallback.Object);

        await decorator.InitializeAsync();
        await decorator.ShutdownAsync();

        primary.Verify(d => d.InitializeAsync(), Times.Once);
        // 兜底下载器同样要初始化：漏掉时命中壳页面会抛“尚未初始化”，兜底等于失效
        fallback.Verify(d => d.InitializeAsync(), Times.Once);
        primary.Verify(d => d.ShutdownAsync(), Times.Once);
        fallback.Verify(d => d.ShutdownAsync(), Times.Once);
    }
}

public class ShellPageDiagnosticsTests
{
    [Fact]
    public void Record_AggregatesByHostAndSortsByCount()
    {
        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();

        diagnostics.Record("https://a.example.com/p1", 10, 500);
        diagnostics.Record("https://a.example.com/p2", 20, 600);
        diagnostics.Record("https://b.example.com/p1", 5, 400);

        var snapshot = diagnostics.Snapshot();

        Assert.Equal(3, snapshot.Total);
        Assert.Equal(2, snapshot.HostCount);
        Assert.Equal("a.example.com", snapshot.Hosts[0].Host);
        Assert.Equal(2, snapshot.Hosts[0].Count);

        // 只留"最近一次"的样本：调阈值看的是最新事实，不是平均值
        Assert.Equal(20, snapshot.Hosts[0].LastVisibleTextChars);
        Assert.Equal(600, snapshot.Hosts[0].LastHtmlChars);
        Assert.Equal("https://a.example.com/p2", snapshot.Hosts[0].LastUrl);
    }

    [Fact]
    public void Record_HostComparisonIsCaseInsensitive()
    {
        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();

        diagnostics.Record("https://Example.COM/a", 1, 100);
        diagnostics.Record("https://example.com/b", 2, 200);

        var snapshot = diagnostics.Snapshot();
        Assert.Equal(1, snapshot.HostCount);
        Assert.Equal(2, snapshot.Hosts[0].Count);
    }

    [Fact]
    public void Record_InvalidUrlIsIgnored()
    {
        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();

        Assert.False(diagnostics.Record("not a url", 0, 10));
        Assert.False(diagnostics.Record(null, 0, 10));
        Assert.False(diagnostics.Record("   ", 0, 10));
        Assert.Equal(0, diagnostics.Snapshot().Total);
    }

    [Fact]
    public void Record_StopsAtMaxHostsAndCountsDrops()
    {
        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();

        for (var i = 0; i < CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics.MaxHosts + 5; i++)
        {
            diagnostics.Record($"https://h{i}.example.com/", 1, 100);
        }

        var snapshot = diagnostics.Snapshot(top: 1000);

        // 上限是防撑爆内存，但丢弃必须可见：否则看起来像"只扫了 200 个域名"
        Assert.Equal(CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics.MaxHosts, snapshot.HostCount);
        Assert.Equal(5, snapshot.DroppedHosts);
        Assert.Equal(CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics.MaxHosts, snapshot.Total);
    }

    [Fact]
    public void Snapshot_HonorsTopAndFloor()
    {
        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();
        for (var i = 0; i < 5; i++)
        {
            diagnostics.Record($"https://h{i}.example.com/", 1, 100);
        }

        Assert.Equal(3, diagnostics.Snapshot(top: 3).Hosts.Count);
        Assert.Single(diagnostics.Snapshot(top: 0).Hosts);
    }

    [Fact]
    public void Reset_ClearsEverything()
    {
        var diagnostics = new CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics();
        diagnostics.Record("https://example.com/a", 1, 100);
        diagnostics.Record("https://example.com/b", 1, 100);

        diagnostics.Reset();

        var snapshot = diagnostics.Snapshot();
        Assert.Equal(0, snapshot.Total);
        Assert.Empty(snapshot.Hosts);
    }
}