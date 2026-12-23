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