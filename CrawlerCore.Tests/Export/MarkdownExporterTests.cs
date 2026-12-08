// <copyright file="MarkdownExporterTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Export;

using CrawlerFramework.CrawlerCore.Export;
using CrawlerFramework.CrawlerEntity.Models;
using Xunit;

/// <summary>
/// Markdown 导出：给人看的形态，正文只放预览，接口列成表格.
/// </summary>
public sealed class MarkdownExporterTests : IDisposable
{
    private readonly string tempDir;

    private readonly MarkdownExporter exporter = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="MarkdownExporterTests"/> class.
    /// </summary>
    public MarkdownExporterTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), "crawler-md-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this.tempDir);
    }

    /// <summary>
    /// 基本结构：标题、目录级信息、URL、状态都要出现.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_WritesHeadingAndMetadata()
    {
        var file = Path.Combine(this.tempDir, "out.md");

        var ok = await this.exporter.ExportAsync(new[] { Result("https://a.test/p", "页面标题", "正文内容") }, file);

        Assert.True(ok);
        var text = await File.ReadAllTextAsync(file);
        Assert.StartsWith("# 抓取结果", text, StringComparison.Ordinal);
        Assert.Contains("记录数：1", text, StringComparison.Ordinal);
        Assert.Contains("## 1. 页面标题", text, StringComparison.Ordinal);
        Assert.Contains("`https://a.test/p`", text, StringComparison.Ordinal);
        Assert.Contains("状态：200（成功）", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 内容指纹要出现在文档里：没有原始字节的部署只能靠它判断内容有没有变；没有指纹时不要留空行.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_WritesContentFingerprintOnlyWhenPresent()
    {
        var withHash = Path.Combine(this.tempDir, "hash.md");
        var result = Result("https://a.test/h", "有指纹", "正文");
        result.DownloadResult!.ContentSha256 = "abcdef0123456789";

        await this.exporter.ExportAsync(new[] { result }, withHash);
        var text = await File.ReadAllTextAsync(withHash);
        Assert.Contains("内容 SHA256：`abcdef0123456789`", text, StringComparison.Ordinal);

        var withoutHash = Path.Combine(this.tempDir, "nohash.md");
        await this.exporter.ExportAsync(new[] { Result("https://a.test/n", "无指纹", "正文") }, withoutHash);
        var raw = await File.ReadAllTextAsync(withoutHash);
        Assert.DoesNotContain("内容 SHA256", raw, StringComparison.Ordinal);
    }

    /// <summary>
    /// 去重后的记录正文是空的：必须写明"与谁相同"，否则读者会以为抓取失败.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_MarksDuplicateRecordWithOriginalUrl()
    {
        var file = Path.Combine(this.tempDir, "dup.md");
        var result = Result("https://a.test/dup", "重复页", string.Empty);
        result.ParseResult!.ExtractedData!["duplicateOf"] = "https://a.test/original";

        await this.exporter.ExportAsync(new[] { result }, file);

        var text = await File.ReadAllTextAsync(file);
        Assert.Contains("重复内容：与 `https://a.test/original` 相同", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 长正文只保留预览，不能把整页塞进文档.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_TruncatesLongBody()
    {
        var file = Path.Combine(this.tempDir, "long.md");
        var body = new string('字', 3000);

        await this.exporter.ExportAsync(new[] { Result("https://a.test/long", "长文", body) }, file);

        var text = await File.ReadAllTextAsync(file);
        Assert.Contains("已截断", text, StringComparison.Ordinal);
        Assert.True(text.Length < 2000, $"文档长度 ${text.Length} 未受控");
    }

    /// <summary>
    /// 捕获的接口要列成表格，URL 里的竖线要转义，否则表格会被切断.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_RendersApiResponseTable()
    {
        var file = Path.Combine(this.tempDir, "api.md");
        var result = Result("https://a.test/p", "带接口", "正文");
        result.ParseResult!.ExtractedData!["apiResponses"] = new List<CapturedApiResponse>
        {
            new() { Url = "/api/a|b.json", StatusCode = 200, OriginalLength = 40 },
        };

        await this.exporter.ExportAsync(new[] { result }, file);

        var text = await File.ReadAllTextAsync(file);
        Assert.Contains("捕获的后台接口（1）", text, StringComparison.Ordinal);
        Assert.Contains("| 接口 | 状态 | 长度 |", text, StringComparison.Ordinal);
        Assert.Contains("/api/a\\|b.json", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 标题里的 Markdown 符号要转义，避免改变文档结构.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_EscapesHeadingMarkup()
    {
        var file = Path.Combine(this.tempDir, "escape.md");

        await this.exporter.ExportAsync(new[] { Result("https://a.test/p", "# 标题 *加粗*", "正文") }, file);

        var text = await File.ReadAllTextAsync(file);
        Assert.Contains("\\# 标题 \\*加粗\\*", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 非 CrawlResult 的数据按 JSON 代码块输出，不猜结构.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_UnknownType_FallsBackToJsonBlock()
    {
        var file = Path.Combine(this.tempDir, "obj.md");

        await this.exporter.ExportAsync(new[] { new { Name = "声纹", Score = 97 } }, file);

        var text = await File.ReadAllTextAsync(file);
        Assert.Contains("```json", text, StringComparison.Ordinal);
        Assert.Contains("声纹", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// 写出的文件不能带 BOM.
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task Export_DoesNotWriteBom()
    {
        var file = Path.Combine(this.tempDir, "bom.md");

        await this.exporter.ExportAsync(new[] { Result("https://a.test/p", "标题", "正文") }, file);

        var bytes = await File.ReadAllBytesAsync(file);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.tempDir))
            {
                Directory.Delete(this.tempDir, true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private static CrawlResult Result(string url, string title, string body)
    {
        return new CrawlResult
        {
            Request = new CrawlRequest { Url = url },
            ProcessedAt = new DateTime(2026, 12, 7, 1, 2, 3, DateTimeKind.Utc),
            DownloadResult = new DownloadResult
            {
                Url = url,
                StatusCode = 200,
                IsSuccess = true,
                ContentType = "text/html",
                ContentLength = body.Length,
                DownloadTimeMs = 42,
            },
            ParseResult = new ParseResult
            {
                Url = url,
                Title = title,
                TextContent = body,
                ExtractedData = new Dictionary<string, object>(),
                Links = new List<string>(),
            },
        };
    }
}