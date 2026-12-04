using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerParser;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests;

/// <summary>
/// AdvancedParser 并发解析回归测试。
/// 历史上 HtmlDocument 是实例字段，5 个 worker 并发解析时互相覆盖，
/// 实测两个不同页面拿到完全相同的标题与正文。这里用并发解析断言每个结果自成一体。
/// </summary>
public sealed class AdvancedParserConcurrencyTests
{
    [Fact]
    public async Task ParseAsync_ConcurrentParses_KeepTheirOwnDocument()
    {
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance);
        const int pageCount = 20;

        var tasks = new List<Task<ParseResult>>(pageCount);
        for (var i = 0; i < pageCount; i++)
        {
            var html = $"<html><head><title>page-{i}</title></head><body><p>body-{i}</p></body></html>";
            tasks.Add(parser.ParseAsync(new DownloadResult
            {
                Url = $"https://example.com/page-{i}",
                Content = html,
                ContentType = "text/html",
                StatusCode = 200,
                IsSuccess = true,
            }));
        }

        var parsed = await Task.WhenAll(tasks);

        for (var i = 0; i < pageCount; i++)
        {
            Assert.Equal($"page-{i}", parsed[i].Title);
            Assert.Contains($"body-{i}", parsed[i].TextContent);
        }
    }

    [Fact]
    public async Task ParseAsync_MalformedHtml_FallsBackToPlainTextInsteadOfThrowing()
    {
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance);

        // 深层畸形嵌套：HtmlAgilityPack 的 FixNestedTags 在个别页面上会抛 InvalidProgramException
        var html = new System.Text.StringBuilder("<html><body>");
        for (var i = 0; i < 300; i++)
        {
            html.Append("<b><i><u>");
        }

        html.Append("hello");
        html.Append("</b>");

        var result = await parser.ParseAsync(new DownloadResult
        {
            Url = "https://example.com/malformed",
            Content = html.ToString(),
            ContentType = "text/html",
            StatusCode = 200,
            IsSuccess = true,
        });

        Assert.NotNull(result);
        Assert.Contains("hello", result.TextContent);
    }
}