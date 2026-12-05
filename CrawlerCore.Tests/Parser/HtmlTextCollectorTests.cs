using CrawlerFramework.CrawlerCore.AI;
using CrawlerFramework.CrawlerCore.Extractors;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerParser;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Parser;

/// <summary>
/// 解析热路径回归测试：正文收集必须跳过脚本/样式，且不得改文档、不得重复解析。
/// </summary>
public sealed class HtmlTextCollectorTests
{
    private const string SampleHtml = """
        <html>
          <head><title>标题</title><style>.a{color:red}</style></head>
          <body>
            <h1>大标题</h1>
            <p>第一段正文，长度足够用于段落统计的判定阈值；这里再补一些字符，把这一段稳定补到五十个汉字以上，确保段落计数逻辑命中，并且继续补充到明显超过阈值。</p>
            <script>var leaked = 'script-text';</script>
            <p>第二段正文，同样补充到五十个字符以上；再写一些内容，保证这一段的长度也稳定超过五十个汉字，便于断言，同时再多写半句确保长度足够。</p>
          </body>
        </html>
        """;

    /// <summary>
    /// 收集文本时要跳过 script/style 的内容。
    /// </summary>
    [Fact]
    public void Collect_SkipsScriptAndStyleText()
    {
        var document = new HtmlDocument();
        document.LoadHtml(SampleHtml);

        var text = HtmlTextCollector.Collect(document.DocumentNode);

        Assert.Contains("第一段正文", text);
        Assert.DoesNotContain("script-text", text);
        Assert.DoesNotContain("color:red", text);
    }

    /// <summary>
    /// 解析结果不应包含脚本正文（旧实现会先复制再解析，容易把脚本带进正文）。
    /// </summary>
    [Fact]
    public async Task ParseAsync_TextContent_ExcludesScriptText()
    {
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance);

        var parsed = await parser.ParseAsync(new DownloadResult
        {
            Url = "https://example.com/a",
            Content = SampleHtml,
            ContentType = "text/html",
            StatusCode = 200,
            IsSuccess = true,
        });

        Assert.Equal("标题", parsed.Title);
        Assert.Contains("第一段正文", parsed.TextContent);
        Assert.DoesNotContain("script-text", parsed.TextContent);
    }

    /// <summary>
    /// 直接传 DOM 的提取路径要能给出正文与结构报告，且段落计数与旧逻辑一致。
    /// </summary>
    [Fact]
    public async Task AiHelper_DocumentOverloads_ProduceContentAndStructure()
    {
        var helper = new AIAssistedHelper(NullLogger<AIAssistedHelper>.Instance);
        var document = new HtmlDocument();
        document.LoadHtml(SampleHtml);

        var content = await helper.ExtractMainContentAsync(document);
        var structure = await helper.AnalyzeStructureAsync(document);

        Assert.Contains("第一段正文", content);
        Assert.DoesNotContain("script-text", content);
        Assert.Contains("# HTML结构分析报告", structure);
        Assert.Contains("- 段落数量: 2", structure);
        Assert.Contains("- H1标题: 1个", structure);
    }

    /// <summary>
    /// 正文清洗要压掉多余空白与空行，但不能把段落黏成一行.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ExtractMainContentAsync_CollapsesWhitespaceAndBlankLines()
    {
        var html = """
            <html><body>
            <article>
              <p>第一段   有   多余空格</p>

              <p>
                第二段
              </p>
            </article>
            </body></html>
            """;

        var document = new HtmlDocument();
        document.LoadHtml(html);
        using var helper = new AIAssistedHelper(NullLogger<AIAssistedHelper>.Instance);

        var text = await helper.ExtractMainContentAsync(document, "https://a.test/1");

        Assert.Contains("第一段 有 多余空格", text, StringComparison.Ordinal);
        Assert.Contains("第二段", text, StringComparison.Ordinal);
        Assert.DoesNotContain("  ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 结构统计改成一次遍历后，标题分级与段落数仍要和逐级 XPath 的结果一致.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ContentExtractor_CountsHeadingsAndParagraphs()
    {
        var html = """
            <html><body>
            <h1>一级</h1><h2>二级 A</h2><h2>二级 B</h2><h3>三级</h3>
            <p>p1</p><p>p2</p><p>p3</p>
            </body></html>
            """;

        var document = new HtmlDocument();
        document.LoadHtml(html);
        var extractor = new ContentExtractor();

        var result = await extractor.ExtractAsync(document, new DownloadResult { Url = "https://a.test/1" });

        Assert.Equal(3, result.Data["ParagraphCount"]);
        Assert.Equal("一级", Assert.Single((List<string>)result.Data["H1Headings"]));
        Assert.Equal(2, ((List<string>)result.Data["H2Headings"]).Count);
        Assert.Single((List<string>)result.Data["H3Headings"]);
        Assert.False(result.Data.ContainsKey("H4Headings"));
    }
}