// <copyright file="ProxyAddressTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 代理地址解析：配置界面教用户写的每一种格式都必须真能装进池子，
/// 尤其是 <c>host:port:user:pass</c> 与 <c>socks5://</c> 这两种以前"校验能过、运行期被丢掉/走错协议"的写法.
/// </summary>
public sealed class ProxyAddressTests
{
    /// <summary>
    /// 不带协议的 host:port 仍是 http 代理.
    /// </summary>
    [Fact]
    public void PlainHostPort_IsHttp()
    {
        Assert.True(ProxyAddress.TryParse("10.0.0.1:8080", out var address, out _));

        Assert.Equal("http", address!.Scheme);
        Assert.Equal("10.0.0.1", address.Host);
        Assert.Equal(8080, address.Port);
        Assert.Equal("http://10.0.0.1:8080", address.Address);
        Assert.False(address.IsSocks);
    }

    /// <summary>
    /// 老式 host:port:user:pass 的凭据不能再被静默丢掉；密码里带冒号时也不许截断.
    /// </summary>
    /// <param name="raw">原始写法.</param>
    /// <param name="expectedPassword">期望密码.</param>
    [Theory]
    [InlineData("10.0.0.1:8080:alice:secret", "secret")]
    [InlineData("10.0.0.1:8080:alice:se:cr:et", "se:cr:et")]
    public void LegacyUserPass_KeepsCredentials(string raw, string expectedPassword)
    {
        Assert.True(ProxyAddress.TryParse(raw, out var address, out _));

        Assert.Equal("alice", address!.UserName);
        Assert.Equal(expectedPassword, address.Password);
    }

    /// <summary>
    /// SOCKS 五种协议都要能解析，并且归一化后协议留在地址里（决定 WebProxy 怎么建）.
    /// </summary>
    /// <param name="raw">原始写法.</param>
    [Theory]
    [InlineData("socks5://127.0.0.1:1080")]
    [InlineData("socks4://127.0.0.1:1080")]
    [InlineData("socks4a://127.0.0.1:1080")]
    public void Socks_IsParsedAsSocks(string raw)
    {
        Assert.True(ProxyAddress.TryParse(raw, out var address, out _));

        Assert.True(address!.IsSocks);
        Assert.Equal("127.0.0.1", address.Host);
        Assert.Equal(1080, address.Port);
        Assert.Equal(raw, address.Address);
    }

    /// <summary>
    /// URL 里的 userinfo 要解开百分号转义：密码含 @ 只能这么写.
    /// </summary>
    [Fact]
    public void SocksWithUserInfo_DecodesEscapes()
    {
        Assert.True(ProxyAddress.TryParse("socks5://alice:p%40ss@127.0.0.1:1080", out var address, out _));

        Assert.Equal("alice", address!.UserName);
        Assert.Equal("p@ss", address.Password);
        Assert.Equal("socks5://127.0.0.1:1080", address.Address);
    }

    /// <summary>
    /// IPv6 保留方括号，否则拼出来的地址没法再被解析.
    /// </summary>
    [Fact]
    public void Ipv6_KeepsBrackets()
    {
        Assert.True(ProxyAddress.TryParse("socks5://[::1]:1080", out var address, out _));

        Assert.Equal("[::1]", address!.Host);
        Assert.Equal("socks5://[::1]:1080", address.Address);
    }

    /// <summary>
    /// 不认识的协议、缺端口、端口越界都必须判为不可用（并在原因里说清是哪一种）.
    /// </summary>
    /// <param name="raw">原始写法.</param>
    /// <param name="expectedInError">错误原因里的关键词.</param>
    [Theory]
    [InlineData("ftp://10.0.0.1:21", "unsupported scheme")]
    [InlineData("socks5://10.0.0.1", "port")]
    [InlineData("10.0.0.1:0", "port")]
    [InlineData("10.0.0.1:70000", "port")]
    [InlineData("10.0.0.1", "host:port")]
    [InlineData("", "empty")]
    public void InvalidInput_IsRejected(string raw, string expectedInError)
    {
        Assert.False(ProxyAddress.TryParse(raw, out var address, out var error));

        Assert.Null(address);
        Assert.Contains(expectedInError, error, StringComparison.OrdinalIgnoreCase);
    }
}
