using System.Text;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Downloader;

/// <summary>
/// 条件请求（304）与调用方自定义请求头。
/// 这两件事以前都是"配了但没用"：304 会被 <c>!IsSuccessStatusCode</c> 判成失败并重试三轮，
/// <see cref="CrawlRequest.AdditionalHeaders"/> 除了被 OpenTelemetry span 遍历一遍，从没真正进过请求。
/// </summary>
public sealed class AdvancedDownloaderConditionalTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(Path.GetTempPath(), "crawler-conditional-tests", Guid.NewGuid().ToString("N"));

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
    public async Task NotModified_IsSuccessWithoutContent_AndKeepsETagForNextRound()
    {
        var body = Encoding.UTF8.GetBytes("<html><body>unchanged</body></html>");
        await using var server = new MiniHttpServer(body, "text/html") { NotModified = true };
        var downloader = this.CreateDownloader();

        var request = new CrawlRequest { Url = server.Url };
        request.AdditionalHeaders["If-None-Match"] = "\"v1\"";
        var result = await downloader.DownloadAsync(request);

        // 304 不是失败：下载器以前把它当 3xx 失败重试三轮，白打三次请求
        Assert.True(result.IsSuccess);
        Assert.True(result.NotModified);
        Assert.Equal(304, result.StatusCode);
        Assert.Equal(0, result.ContentLength);

        // 没有正文：不能把空串当内容返回，否则上层解析得到空结果、还可能覆盖已有数据
        Assert.True(string.IsNullOrEmpty(result.Content));
        Assert.True(string.IsNullOrEmpty(result.ContentFile));
        Assert.Empty(result.RawData);

        // 条件头真的上线了（这是 304 成立的前提）
        Assert.Contains("If-None-Match: \"v1\"", server.Requests[0], StringComparison.OrdinalIgnoreCase);

        // 只在首次请求打一次：304 命中不该触发重试
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task AdditionalHeaders_AreActuallySent()
    {
        var body = Encoding.UTF8.GetBytes("<html><body>headers</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();

        var request = new CrawlRequest { Url = server.Url };
        request.AdditionalHeaders["X-Crawl-Token"] = "abc123";
        request.AdditionalHeaders["Accept-Language"] = "zh-CN,zh;q=0.9";

        var result = await downloader.DownloadAsync(request);

        Assert.True(result.IsSuccess);
        var seen = server.Requests[0];
        Assert.Contains("X-Crawl-Token: abc123", seen, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Accept-Language: zh-CN,zh;q=0.9", seen, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AdditionalHeaders_CannotOverrideRangeOrIfRange()
    {
        // Range/If-Range 是续传语义，被配置覆盖会拼出"看着完整、内容错位"的文件
        var body = Encoding.UTF8.GetBytes("<html><body>range guard</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();

        var request = new CrawlRequest { Url = server.Url };
        request.AdditionalHeaders["Range"] = "bytes=5-";
        request.AdditionalHeaders["If-Range"] = "\"bogus\"";
        request.AdditionalHeaders["X-Crawl-Token"] = "still-sent";

        var result = await downloader.DownloadAsync(request);

        Assert.True(result.IsSuccess);
        var seen = server.Requests[0];
        Assert.DoesNotContain("Range: bytes=5-", seen, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("If-Range:", seen, StringComparison.OrdinalIgnoreCase);

        // 其他头不受牵连
        Assert.Contains("X-Crawl-Token: still-sent", seen, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AdditionalHeaders_ReplaceBuiltInDefaultInsteadOfAppending()
    {
        // 以前只 Add 不 Remove 的话会变成 "gzip, deflate, br, identity" 这类多值，
        // 服务端可能选到调用方并不想要的那个编码
        var body = Encoding.UTF8.GetBytes("<html><body>encoding</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();

        var request = new CrawlRequest { Url = server.Url };
        request.AdditionalHeaders["Accept-Encoding"] = "identity";

        await downloader.DownloadAsync(request);

        var encodingLines = server.Requests[0]
            .Split("\r\n")
            .Where(line => line.StartsWith("Accept-Encoding:", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Single(encodingLines);
        Assert.Equal("Accept-Encoding: identity", encodingLines[0].Trim(), ignoreCase: true);
    }

    [Fact]
    public async Task ResponseHeaders_IncludeContentHeaders_LastModifiedIsNotLost()
    {
        // 回归：Last-Modified 在 response.Content.Headers 里，只读 response.Headers 会丢掉它，
        // 结果是 UrlState.LastModified 永远为空、只剩 ETag 一个校验器可用
        var body = Encoding.UTF8.GetBytes("<html><body>last modified</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Equal("\"v1\"", result.Headers["ETag"]);
        Assert.Equal("Tue, 01 Dec 2026 08:00:00 GMT", result.Headers["Last-Modified"]);
    }

    private AdvancedDownloader CreateDownloader()
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 2,
        };

        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 2),
            new RotatingUserAgentService(null),
            new ProxyManager(null),
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 2));

        config.RetryPolicy.MaxRetries = 0;
        downloader.Timeout = TimeSpan.FromSeconds(10);
        return downloader;
    }
}
