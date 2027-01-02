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
    // 第 105 项：端口没开从 Network 里拆出来，处置是"查服务/查代理"，不是"再重试一遍"
    [InlineData("由于目标计算机积极拒绝，无法连接。", "ConnectError")]
    [InlineData(null, "Network")]
    public void Classify_NoResponse_UsesMessageToSplitTimeouts(string? message, string expected)
    {
        Assert.Equal(expected, ErrorClassifier.Classify(0, message));
    }

    /// <summary>
    /// 域名解析、连接建立、TLS 握手三种"根本连不上"必须各成一桶.
    /// </summary>
    [Theory]
    [InlineData("No such host is known. (no-such-host.invalid:80)", "DnsError")]
    [InlineData("Name or service not known", "DnsError")]
    [InlineData("不知道这样的主机。", "DnsError")]
    [InlineData("Connection refused (127.0.0.1:9)", "ConnectError")]
    [InlineData("远程主机强迫关闭了一个现有的连接。", "ConnectError")]
    // 实测 8140 端口 accept 后立刻 close：Windows 给的是 ConnectionAborted + "你的主机中的软件中止了一个已建立的连接"
    [InlineData("Unable to read data from the transport connection: 你的主机中的软件中止了一个已建立的连接。", "ConnectError")]
    [InlineData("The SSL connection could not be established", "TlsError")]
    [InlineData("The remote certificate is invalid according to the validation procedure.", "TlsError")]
    public void Classify_TransportFailures_AreSplit(string message, string expected)
    {
        Assert.Equal(expected, ErrorClassifier.Classify(0, message));
    }

    /// <summary>
    /// TLS 必须排在连接之前：Windows 上握手被对端关掉时，内层文案是"连接被重置"，外层才是 SSL.
    /// </summary>
    [Fact]
    public void Classify_TlsWinsOverConnectionReset()
    {
        var message = "The SSL connection could not be established, see inner exception. 远程主机强迫关闭了一个现有的连接。";

        Assert.Equal(ErrorClassifier.TlsError, ErrorClassifier.Classify(0, message));
    }

    /// <summary>
    /// 下载器给了明确类型时，文案不能把它改回去（Network 是兜底名，会被覆盖，所以这里直接判空）.
    /// </summary>
    [Fact]
    public void Classify_ExplicitDnsType_IsKept()
    {
        Assert.Equal(ErrorClassifier.DnsError, ErrorClassifier.Classify(0, "任意文案", ErrorClassifier.DnsError));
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
        Assert.Contains(ErrorClassifier.DnsError, ErrorClassifier.AllTypes);
        Assert.Contains(ErrorClassifier.ConnectError, ErrorClassifier.AllTypes);
        Assert.Contains(ErrorClassifier.TlsError, ErrorClassifier.AllTypes);
        Assert.Contains(ErrorClassifier.CircuitOpen, ErrorClassifier.AllTypes);
    }

    /// <summary>
    /// 熔断跳过必须单独成桶：它一次请求都没发出去，不是网络故障（第 148 项）.
    /// </summary>
    /// <remarks>
    /// 修前实测：一轮真实抓取 7 条死信里有 5 条是"域名熔断中，未发起请求"，全被记成 Network，
    /// 面板上写成"其它网络错误 5"—— 排障的人会去查网络、查代理、查 DNS，而站点一次都没被访问。
    /// </remarks>
    [Fact]
    public void Classify_CircuitOpenMessage_IsNotNetwork()
    {
        const string message = "域名熔断中，未发起请求";

        Assert.Equal(ErrorClassifier.CircuitOpen, ErrorClassifier.Classify(0, message));
        Assert.NotEqual(ErrorClassifier.Network, ErrorClassifier.Classify(0, message));

        // 明确类型优先：下载器给 CircuitOpen 时，文案为空也不该掉回 Network
        Assert.Equal(ErrorClassifier.CircuitOpen, ErrorClassifier.Classify(0, null, ErrorClassifier.CircuitOpen));
    }

    /// <summary>
    /// 熔断跳过的文案判断排在 DNS/连接/TLS 之前：它虽然也带"请求"字样，但不是网络层结果.
    /// </summary>
    [Fact]
    public void IsCircuitOpenMessage_DoesNotSwallowRealTransportFailures()
    {
        Assert.True(ErrorClassifier.IsCircuitOpenMessage("域名熔断中，未发起请求"));
        Assert.True(ErrorClassifier.IsCircuitOpenMessage("Circuit breaker is open for example.com"));
        Assert.False(ErrorClassifier.IsCircuitOpenMessage("Connection refused (127.0.0.1:9)"));
        Assert.False(ErrorClassifier.IsCircuitOpenMessage(null));

        // 真实传输失败仍按原规则归桶，不能被这条文案规则抢走
        Assert.Equal(ErrorClassifier.ConnectError, ErrorClassifier.Classify(0, "Connection refused"));
        Assert.Equal(ErrorClassifier.DnsError, ErrorClassifier.Classify(0, "No such host is known."));
    }
}
