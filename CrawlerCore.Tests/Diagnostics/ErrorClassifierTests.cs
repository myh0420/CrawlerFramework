// <copyright file="ErrorClassifierTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Diagnostics;

using CrawlerFramework.CrawlerEntity.Models;
using Xunit;

/// <summary>
/// 错误分类口径：429 必须和 403 分开，超时必须分出"等响应头"与"读正文卡住".
/// </summary>
/// <remarks>
/// 这几条不是文字游戏：403 要换 UA/代理，429 只能等；等响应头该调 timeoutSeconds 或降并发，
/// 读正文卡住说明服务端发一半撂挑子。混成一个桶，面板给的建议就是错的。
/// </remarks>
public sealed class ErrorClassifierTests
{
    /// <summary>
    /// 429 归限流，不再算反爬.
    /// </summary>
    [Fact]
    public void Classify_429_IsRateLimited()
    {
        Assert.Equal(ErrorClassifier.RateLimited, ErrorClassifier.Classify(429, null));
    }

    /// <summary>
    /// 403 仍是反爬.
    /// </summary>
    [Fact]
    public void Classify_403_StaysAntiBot()
    {
        Assert.Equal(ErrorClassifier.AntiBot, ErrorClassifier.Classify(403, null));
    }

    /// <summary>
    /// 下载器给了明确类型就优先采用，不被状态码推断顶掉.
    /// </summary>
    [Fact]
    public void Classify_ExplicitType_WinsOverStatusCode()
    {
        Assert.Equal(ErrorClassifier.RateLimited, ErrorClassifier.Classify(429, null, ErrorClassifier.RateLimited));
        Assert.Equal(ErrorClassifier.TimeoutHeader, ErrorClassifier.Classify(0, "任意文案", ErrorClassifier.TimeoutHeader));
        Assert.Equal(ErrorClassifier.Timeout, ErrorClassifier.Classify(0, "请求超时：2s 内没有收到响应头", ErrorClassifier.Timeout));
    }

    /// <summary>
    /// 明确但不在分类表里的类型（HttpStatus / Redirect 这类枚举名）回落状态码推断，不能记成 Unknown.
    /// </summary>
    [Theory]
    [InlineData(404, "HttpStatus", "Http")]
    [InlineData(403, "HttpStatus", "AntiBot")]
    [InlineData(429, "HttpStatus", "RateLimited")]
    [InlineData(408, "HttpStatus", "Timeout")]
    public void Classify_UnknownExplicitType_FallsBackToStatusCode(int statusCode, string errorType, string expected)
    {
        Assert.Equal(expected, ErrorClassifier.Classify(statusCode, null, errorType));
    }

    /// <summary>
    /// Redirect 是明确类型，必须留在分类表里（账本才不会把它归 Unknown）.
    /// </summary>
    [Fact]
    public void Classify_Redirect_IsKept()
    {
        Assert.Equal(ErrorClassifier.Redirect, ErrorClassifier.Classify(302, null, ErrorClassifier.Redirect));
        Assert.Contains(ErrorClassifier.Redirect, ErrorClassifier.AllTypes);
    }

    /// <summary>
    /// HttpStatus 是占位符，不参与类型判定.
    /// </summary>
    [Fact]
    public void IsStatusCodePlaceholder_OnlyMatchesHttpStatus()
    {
        Assert.True(ErrorClassifier.IsStatusCodePlaceholder("HttpStatus"));
        Assert.True(ErrorClassifier.IsStatusCodePlaceholder("httpstatus"));
        Assert.False(ErrorClassifier.IsStatusCodePlaceholder("RateLimited"));
        Assert.False(ErrorClassifier.IsStatusCodePlaceholder(null));
    }

    /// <summary>
    /// 没有响应（状态码 0）时按文案分辨超时阶段：老数据靠这一步才分得开.
    /// </summary>
    [Theory]
    [InlineData("请求超时：2s 内没有收到响应头（本轮 timeoutSeconds）", "TimeoutHeader")]
    [InlineData("读取响应体超过 30s 没有收到数据", "TimeoutBody")]
    [InlineData("请求超时", "Timeout")]
    [InlineData("由于目标计算机积极拒绝，无法连接。", "Network")]
    [InlineData(null, "Network")]
    public void Classify_NoResponse_UsesMessageToSplitTimeouts(string? message, string expected)
    {
        Assert.Equal(expected, ErrorClassifier.Classify(0, message));
    }

    /// <summary>
    /// 408 / 504 是服务端明说的超时，归超时合计口径.
    /// </summary>
    [Theory]
    [InlineData(408)]
    [InlineData(504)]
    public void Classify_ServerTimeoutStatus_IsTimeout(int statusCode)
    {
        Assert.Equal(ErrorClassifier.Timeout, ErrorClassifier.Classify(statusCode, null));
    }

    /// <summary>
    /// 分类表必须包含所有会被写进分布的桶，否则前端图例会多出一个没人认识的类型.
    /// </summary>
    [Fact]
    public void AllTypes_ContainsEveryTimeoutPhaseAndRateLimited()
    {
        Assert.Contains(ErrorClassifier.Timeout, ErrorClassifier.AllTypes);
        Assert.Contains(ErrorClassifier.TimeoutHeader, ErrorClassifier.AllTypes);
        Assert.Contains(ErrorClassifier.TimeoutBody, ErrorClassifier.AllTypes);
        Assert.Contains(ErrorClassifier.RateLimited, ErrorClassifier.AllTypes);
        Assert.Contains(ErrorClassifier.AntiBot, ErrorClassifier.AllTypes);
    }
}
