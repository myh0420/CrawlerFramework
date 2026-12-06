// <copyright file="ApiResponseCollectorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Downloader;

using System.Text;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerDownloader.Headless;
using Xunit;

/// <summary>
/// 后台 API 响应收集器的过滤、截断与上限。
/// </summary>
public class ApiResponseCollectorTests
{
    [Theory]
    [InlineData(200, "application/json; charset=utf-8", "xhr", true)]
    [InlineData(200, "application/json", "fetch", true)]
    [InlineData(204, "application/json", "fetch", true)]
    [InlineData(404, "application/json", "fetch", false)]
    [InlineData(500, "application/json", "xhr", false)]
    [InlineData(200, "text/html", "fetch", false)]
    [InlineData(200, "application/json", "document", false)]
    [InlineData(200, "", "xhr", false)]
    public void IsCandidate_FiltersByStatusTypeAndContent(int status, string contentType, string resourceType, bool expected)
    {
        Assert.Equal(expected, ApiResponseCollector.IsCandidate(status, contentType, resourceType));
    }

    [Fact]
    public void TryAdd_TruncatesLongBody()
    {
        var collector = new ApiResponseCollector(5, 512);
        var body = Encoding.UTF8.GetBytes(new string('x', 2000));

        Assert.True(collector.TryAdd("https://api.example.com/list", 200, "application/json", body));

        var captured = Assert.Single(collector.Captured);
        Assert.Equal(512, captured.Body.Length);
        Assert.Equal(2000, captured.OriginalLength);
        Assert.True(captured.IsTruncated);
        Assert.Equal(200, captured.StatusCode);
        Assert.Equal("https://api.example.com/list", captured.Url);
    }

    [Fact]
    public void TryAdd_StopsAtMaxResponses()
    {
        var collector = new ApiResponseCollector(2, 1024);

        Assert.True(collector.TryAdd("u1", 200, "application/json", Encoding.UTF8.GetBytes("{}")));
        Assert.True(collector.TryAdd("u2", 200, "application/json", Encoding.UTF8.GetBytes("{}")));
        Assert.False(collector.TryAdd("u3", 200, "application/json", Encoding.UTF8.GetBytes("{}")));
        Assert.Equal(2, collector.Captured.Count);
    }

    [Fact]
    public void TryAdd_RejectsEmptyBody()
    {
        var collector = new ApiResponseCollector(2, 1024);

        Assert.False(collector.TryAdd("u1", 200, "application/json", null));
        Assert.False(collector.TryAdd("u2", 200, "application/json", []));
        Assert.Empty(collector.Captured);
    }

    [Fact]
    public async Task TryAdd_ConcurrentWriters_NeverExceedLimit()
    {
        var collector = new ApiResponseCollector(10, 1024);
        var body = Encoding.UTF8.GetBytes("{\"ok\":1}");

        await Parallel.ForAsync(0, 200, (i, _) =>
        {
            collector.TryAdd($"u{i}", 200, "application/json", body);
            return default;
        });

        Assert.Equal(10, collector.Captured.Count);
    }
}