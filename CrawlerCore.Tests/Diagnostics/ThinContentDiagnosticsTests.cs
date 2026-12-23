// <copyright file="ThinContentDiagnosticsTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Diagnostics;

using CrawlerFramework.CrawlerEntity.Diagnostics;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerParser;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 薄正文诊断：minContentLength 到底有没有被读、按域名数得对不对、非空白口径能不能挡住缩进撑长度。
/// </summary>
public sealed class ThinContentDiagnosticsTests
{
    /// <summary>
    /// 同一域名累加，不同域名分开；快照按条数降序。
    /// </summary>
    [Fact]
    public void Record_AggregatesPerHostAndOrdersByCount()
    {
        var diagnostics = new ThinContentDiagnostics();

        diagnostics.Record("https://a.test/1", 10, 100);
        diagnostics.Record("https://a.test/2", 30, 100);
        diagnostics.Record("https://b.test/1", 5, 100);

        var snapshot = diagnostics.Snapshot();

        Assert.Equal(3, snapshot.Total);
        Assert.Equal(2, snapshot.HostCount);
        Assert.Equal(5, snapshot.MinContentChars);
        Assert.Equal("a.test", snapshot.Hosts[0].Host);
        Assert.Equal(2, snapshot.Hosts[0].Count);
        Assert.Equal(30, snapshot.Hosts[0].LastContentChars);
        Assert.Equal(100, snapshot.Hosts[0].LastThreshold);
        Assert.Equal("https://a.test/2", snapshot.Hosts[0].LastUrl);
    }

    /// <summary>
    /// 非法/空地址不收录，也不能算进"域名数"。
    /// </summary>
    [Fact]
    public void Record_InvalidUrl_IsIgnored()
    {
        var diagnostics = new ThinContentDiagnostics();

        Assert.False(diagnostics.Record(null, 1, 100));
        Assert.False(diagnostics.Record("not-a-url", 1, 100));
        Assert.Equal(0, diagnostics.Snapshot().Total);
    }

    /// <summary>
    /// 域名数上限是内存护栏：满了以后新域名被丢弃并计数，已收录的继续累加。
    /// </summary>
    [Fact]
    public void Record_OverMaxHosts_DropsNewButKeepsExisting()
    {
        var diagnostics = new ThinContentDiagnostics();

        for (var i = 0; i < ThinContentDiagnostics.MaxHosts; i++)
        {
            Assert.True(diagnostics.Record($"https://h{i}.test/", 1, 100));
        }

        Assert.False(diagnostics.Record("https://overflow.test/", 1, 100));
        Assert.True(diagnostics.Record("https://h0.test/again", 1, 100));

        var snapshot = diagnostics.Snapshot(top: 1);

        Assert.Equal(ThinContentDiagnostics.MaxHosts, snapshot.HostCount);
        Assert.Equal(1, snapshot.DroppedHosts);
        Assert.Single(snapshot.Hosts);
    }

    /// <summary>
    /// Reset 要把计数与丢弃数一起归零。
    /// </summary>
    [Fact]
    public void Reset_ClearsAll()
    {
        var diagnostics = new ThinContentDiagnostics();
        diagnostics.Record("https://a.test/", 1, 100);

        diagnostics.Reset();

        var snapshot = diagnostics.Snapshot();
        Assert.Equal(0, snapshot.Total);
        Assert.Equal(0, snapshot.HostCount);
        Assert.Equal(0, snapshot.DroppedHosts);
    }

    /// <summary>
    /// 阈值没配（0）时解析器不该记录：没有阈值就没有"薄"这个结论。
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ParseAsync_ThresholdZero_DoesNotRecord()
    {
        var diagnostics = new ThinContentDiagnostics();
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance, minContentLength: 0, thinContentDiagnostics: diagnostics);

        var result = await parser.ParseAsync(Html("https://thin.test/a", "<p>短</p>"));

        Assert.Equal(0, diagnostics.Snapshot().Total);
        Assert.False(result.ExtractedData.ContainsKey("thinContent"));
    }

    /// <summary>
    /// 正文短于阈值要打标，并且长度按"非空白字符"算：满页空白不能把短页面撑过阈值。
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ParseAsync_ShortContent_IsRecordedAndMarked()
    {
        var diagnostics = new ThinContentDiagnostics();
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance, minContentLength: 20, thinContentDiagnostics: diagnostics);

        // 纯文本走原文：字符长度 22，但有效字符只有 3 个——按 string.Length 会被判成"够长"
        var download = new DownloadResult
        {
            Url = "https://thin.test/indent",
            ContentType = "text/plain",
            Content = "    短    正    文    ",
            IsSuccess = true,
            StatusCode = 200,
        };

        var result = await parser.ParseAsync(download);

        Assert.Equal("true", result.ExtractedData["thinContent"]);
        Assert.Equal(3, result.ExtractedData["contentChars"]);

        var stat = Assert.Single(diagnostics.Snapshot().Hosts);
        Assert.Equal("thin.test", stat.Host);
        Assert.Equal(3, stat.LastContentChars);
        Assert.Equal(20, stat.LastThreshold);
    }

    /// <summary>
    /// 正文够长就不该记：这条判据误报一次，运维就会开始忽略它。
    /// </summary>
    /// <returns>异步任务.</returns>
    [Fact]
    public async Task ParseAsync_LongContent_IsNotRecorded()
    {
        var diagnostics = new ThinContentDiagnostics();
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance, minContentLength: 10, thinContentDiagnostics: diagnostics);

        var result = await parser.ParseAsync(Html("https://ok.test/a", "<p>这是一段足够长的正常正文，超过十个有效字符。</p>"));

        Assert.Equal(0, diagnostics.Snapshot().Total);
        Assert.False(result.ExtractedData.ContainsKey("thinContent"));
    }

    private static DownloadResult Html(string url, string body) => new()
    {
        Url = url,
        ContentType = "text/html",
        Content = "<html><body>" + body + "</body></html>",
        IsSuccess = true,
        StatusCode = 200,
    };
}
