// <copyright file="ApiResponseAttachTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Parser;

using System.Collections.Generic;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerParser;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 解析器把渲染阶段捕获的接口响应带进解析结果。
/// </summary>
public class ApiResponseAttachTests
{
    [Fact]
    public async Task ParseAsync_CarriesCapturedApiResponsesIntoExtractedData()
    {
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance);
        var download = new DownloadResult
        {
            Url = "https://spa.example.com/list",
            ContentType = "text/html",
            Content = "<html><body><div id=\"app\"></div></body></html>",
            IsSuccess = true,
            ApiResponses =
            [
                new CapturedApiResponse
                {
                    Url = "https://spa.example.com/api/list?page=1",
                    StatusCode = 200,
                    ContentType = "application/json",
                    Body = "{\"total\":2,\"items\":[1,2]}",
                    OriginalLength = 25,
                },
            ],
        };

        var result = await parser.ParseAsync(download);

        var list = Assert.IsType<List<Dictionary<string, object>>>(result.ExtractedData["apiResponses"]);
        var first = Assert.Single(list);
        Assert.Equal("https://spa.example.com/api/list?page=1", first["url"]);
        Assert.Equal(200, first["status"]);
        Assert.Equal("{\"total\":2,\"items\":[1,2]}", first["body"]);
    }

    [Fact]
    public async Task ParseAsync_WithEmptyHtmlButCapturedApi_StillCarriesResponses()
    {
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance);
        var download = new DownloadResult
        {
            Url = "https://spa.example.com/empty",
            ContentType = "text/html",
            Content = string.Empty,
            ApiResponses =
            [
                new CapturedApiResponse { Url = "https://spa.example.com/api/x", StatusCode = 200, Body = "{\"a\":1}" },
            ],
        };

        var result = await parser.ParseAsync(download);

        Assert.True(result.ExtractedData.ContainsKey("apiResponses"));
        Assert.Single(Assert.IsType<List<Dictionary<string, object>>>(result.ExtractedData["apiResponses"]));
    }

    [Fact]
    public async Task ParseAsync_WithoutCapturedApi_DoesNotAddKey()
    {
        var parser = new AdvancedParser(NullLogger<AdvancedParser>.Instance);
        var download = new DownloadResult
        {
            Url = "https://plain.example.com/",
            ContentType = "text/html",
            Content = "<html><body><p>普通页面正文，长度足够用于解析测试。</p></body></html>",
        };

        var result = await parser.ParseAsync(download);

        Assert.False(result.ExtractedData.ContainsKey("apiResponses"));
    }
}