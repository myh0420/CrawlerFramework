// <copyright file="EffectiveUrlTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Extractor;

using System.Text.Json;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.Extractors;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Diagnostics;
using CrawlerFramework.CrawlerEntity.Models;
using HtmlAgilityPack;
using Xunit;

/// <summary>
/// 解析基准取值：有最终落地地址用最终地址，没有才退回请求地址.
/// </summary>
/// <remarks>
/// 这一组盯的是"302 之后相对链接该相对谁"。之前基准恒为原始请求地址，
/// 于是 /a 跳到 /b/ 的页面里 <c>detail.html</c> 被拼成 /detail.html，
/// 内链全部指错且无任何日志。选择"加一个计算属性"而不是在每个提取器里各写一遍三元表达式，
/// 就是为了让这个判定只有一个出错的余地。
/// </remarks>
public sealed class EffectiveUrlTests
{
    /// <summary>
    /// 没有最终地址时退回请求地址.
    /// </summary>
    [Fact]
    public void EffectiveUrl_NoFinalUrl_FallsBackToRequestUrl()
    {
        var result = new DownloadResult { Url = "https://a.test/a" };

        Assert.Equal("https://a.test/a", result.EffectiveUrl);
    }

    /// <summary>
    /// 有最终地址时以最终地址为准.
    /// </summary>
    [Fact]
    public void EffectiveUrl_WithFinalUrl_ReturnsFinalUrl()
    {
        var result = new DownloadResult
        {
            Url = "https://a.test/a",
            FinalUrl = "https://a.test/b/",
        };

        Assert.Equal("https://a.test/b/", result.EffectiveUrl);
    }

    /// <summary>
    /// 两个都空时给空串，不抛.
    /// </summary>
    [Fact]
    public void EffectiveUrl_BothEmpty_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, new DownloadResult().EffectiveUrl);
    }

    /// <summary>
    /// 302 到 /b/ 后，页面里的相对链接必须相对 /b/ 拼 —— 修前的错就在这里.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_RedirectedPage_ResolvesRelativeLinkAgainstFinalUrl()
    {
        var extractor = new LinkExtractor();

        var result = await extractor.ExtractAsync(
            Load("<html><body><a href=\"detail.html\">详情</a></body></html>"),
            new DownloadResult
            {
                Url = "https://a.test/a",
                FinalUrl = "https://a.test/b/",
                ContentType = "text/html",
                IsSuccess = true,
                StatusCode = 200,
            });

        Assert.Equal("https://a.test/b/detail.html", Assert.Single(result.Links));
    }

    /// <summary>
    /// 没有重定向时行为与修前一致：相对请求地址拼.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_NoRedirect_ResolvesRelativeLinkAgainstRequestUrl()
    {
        var extractor = new LinkExtractor();

        var result = await extractor.ExtractAsync(
            Load("<html><body><a href=\"detail.html\">详情</a></body></html>"),
            new DownloadResult
            {
                Url = "https://a.test/a",
                ContentType = "text/html",
                IsSuccess = true,
                StatusCode = 200,
            });

        Assert.Equal("https://a.test/detail.html", Assert.Single(result.Links));
    }

    /// <summary>
    /// 图片 src 走同一条基准.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractAsync_RedirectedPage_ResolvesImageSrcAgainstFinalUrl()
    {
        var extractor = new LinkExtractor();

        var result = await extractor.ExtractAsync(
            Load("<html><body><img src=\"img/p.png\"></body></html>"),
            new DownloadResult
            {
                Url = "https://a.test/a",
                FinalUrl = "https://a.test/b/",
                ContentType = "text/html",
                IsSuccess = true,
                StatusCode = 200,
            });

        Assert.Equal("https://a.test/b/img/p.png", result.Data["Image_0"]);
    }

    /// <summary>
    /// 计算属性不能变成响应里的新键：结果链路的键序是机读契约，多一个恒等冗余键就是形状变更.
    /// </summary>
    [Fact]
    public void Serialize_DoesNotEmitEffectiveUrl()
    {
        var json = JsonSerializer.Serialize(
            new DownloadResult { Url = "https://a.test/a", FinalUrl = "https://a.test/b/" },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.Contains("\"finalUrl\":\"https://a.test/b/\"", json, System.StringComparison.Ordinal);
        Assert.DoesNotContain("effectiveUrl", json, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EffectiveUrl", json, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// 选择器指纹按最终地址的主机归属：跨主机 302 后页面属于目标主机.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task SelectorExtractor_RedirectedPage_RecordsHitAgainstFinalHost()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "crawler-effurl-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var diagnostics = new SelectorHitDiagnostics();
            var config = new SelectorExtractionConfig
            {
                Enabled = true,
                Adaptive = false,
                FingerprintPath = System.IO.Path.Combine(directory, "fingerprints.json"),
                Rules = [new SelectorFieldRule { Name = "price", XPath = "//div[@class='price']" }],
            };

            var store = new FileSelectorFingerprintStore(
                config.FingerprintPath,
                100,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FileSelectorFingerprintStore>.Instance);

            var extractor = new SelectorExtractor(
                config,
                store,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                diagnostics);

            await extractor.ExtractAsync(
                Load("<html><body><div class=\"price\">¥99</div></body></html>"),
                new DownloadResult
                {
                    Url = "https://origin.test/a",
                    FinalUrl = "https://target.test/b/",
                    ContentType = "text/html",
                    IsSuccess = true,
                    StatusCode = 200,
                });

            var rule = Assert.Single(diagnostics.Snapshot().Rules);
            Assert.Equal("target.test", rule.Host);
            Assert.Equal("https://target.test/b/", rule.LastUrl);
        }
        finally
        {
            try
            {
                System.IO.Directory.Delete(directory, true);
            }
            catch
            {
                // 临时目录清理失败不影响断言结论
            }
        }
    }

    private static HtmlDocument Load(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        return document;
    }
}
