// <copyright file="ProxyAddress.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration;

using System;

/// <summary>
/// 一条代理地址的唯一解析口径：配置文件校验、代理池装载、界面上写下的字符串，
/// 都必须按同一套规则理解，否则"校验通过但装不进池子"这种错会反复出现.
/// </summary>
/// <remarks>
/// <para>
/// 支持四种写法：
/// </para>
/// <list type="bullet">
///   <item><description><c>host:port</c>（默认 http 代理）</description></item>
///   <item><description><c>host:port:user:pass</c>（老式写法，配置界面一直在教用户这么填）</description></item>
///   <item><description><c>scheme://host:port</c>，scheme 见 <see cref="SupportedSchemes"/></description></item>
///   <item><description><c>scheme://user:pass@host:port</c>（密码里的特殊字符需百分号转义）</description></item>
/// </list>
/// <para>
/// 端口必须显式写：<c>socks5://host</c> 这类没有默认端口的协议不存在"猜一个"的余地，
/// 猜 1080 只会把配置错误变成更难查的连接失败。
/// </para>
/// </remarks>
public sealed record ProxyAddress
{
    /// <summary>
    /// 支持的代理协议。
    /// </summary>
    /// <remarks>
    /// <c>socks4a</c> 与 <c>socks4</c> 的区别是"域名交给代理解析"还是"本地先解析成 IP"：
    /// 走 socks4a 才能让目标域名不出现在本地 DNS 查询里，两者都由 .NET 的
    /// <see cref="System.Net.WebProxy"/> 直接支持，不需要额外库。
    /// </remarks>
    public static readonly string[] SupportedSchemes = ["http", "https", "socks4", "socks4a", "socks5"];

    /// <summary>
    /// 初始化 <see cref="ProxyAddress"/>.
    /// </summary>
    /// <param name="scheme">协议（小写）.</param>
    /// <param name="host">主机，IPv6 保留方括号.</param>
    /// <param name="port">端口.</param>
    /// <param name="userName">用户名（可为空）.</param>
    /// <param name="password">密码（可为空）.</param>
    public ProxyAddress(string scheme, string host, int port, string userName = "", string password = "")
    {
        this.Scheme = scheme;
        this.Host = host;
        this.Port = port;
        this.UserName = userName;
        this.Password = password;
    }

    /// <summary>
    /// Gets 协议（小写）.
    /// </summary>
    public string Scheme { get; }

    /// <summary>
    /// Gets 主机.
    /// </summary>
    public string Host { get; }

    /// <summary>
    /// Gets 端口.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// Gets 用户名.
    /// </summary>
    public string UserName { get; }

    /// <summary>
    /// Gets 密码.
    /// </summary>
    public string Password { get; }

    /// <summary>
    /// Gets a value indicating whether 是否走 SOCKS 协议.
    /// </summary>
    public bool IsSocks => this.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets 归一化地址：<c>scheme://host:port</c>（不含凭据，可用于日志与去重）.
    /// </summary>
    public string Address => $"{this.Scheme}://{this.Host}:{this.Port}";

    /// <summary>
    /// 解析一条代理地址.
    /// </summary>
    /// <param name="raw">原始字符串.</param>
    /// <param name="address">解析结果，失败时为 null.</param>
    /// <param name="error">失败原因（英文短语，用于校验器直接拼进错误列表）.</param>
    /// <returns>true 表示可用.</returns>
    public static bool TryParse(string? raw, out ProxyAddress? address, out string error)
    {
        address = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "address is empty";
            return false;
        }

        var text = raw.Trim();

        // 带协议的写法交给 Uri：userinfo、IPv6 方括号、百分号转义都不需要自己拆
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            {
                error = "not a valid URL";
                return false;
            }

            var scheme = uri.Scheme.ToLowerInvariant();
            if (Array.IndexOf(SupportedSchemes, scheme) < 0)
            {
                error = $"unsupported scheme '{scheme}' (allowed: {string.Join(", ", SupportedSchemes)})";
                return false;
            }

            if (string.IsNullOrWhiteSpace(uri.Host))
            {
                error = "host is missing";
                return false;
            }

            if (uri.Port is <= 0 or > 65535)
            {
                error = "port is missing or out of range";
                return false;
            }

            var (user, pass) = SplitUserInfo(uri.UserInfo);
            address = new ProxyAddress(scheme, uri.Host, uri.Port, user, pass);
            return true;
        }

        // 无协议：host:port，或老式 host:port:user:pass
        var parts = text.Split(':');
        if (parts.Length < 2)
        {
            error = "expected host:port";
            return false;
        }

        var hostPart = parts[0].Trim();
        if (hostPart.Length == 0)
        {
            error = "host is missing";
            return false;
        }

        if (!int.TryParse(parts[1], out var port) || port is <= 0 or > 65535)
        {
            error = "port is missing or out of range";
            return false;
        }

        var userName = parts.Length >= 3 ? parts[2] : string.Empty;

        // 密码里本来就可能带冒号，多出来的段一律并回密码，而不是当成脏数据丢掉
        var password = parts.Length >= 4 ? string.Join(":", parts[3..]) : string.Empty;

        address = new ProxyAddress("http", hostPart, port, userName, password);
        return true;
    }

    /// <summary>
    /// 归一化为 <c>scheme://host:port</c>；解析不出时返回 null.
    /// </summary>
    /// <param name="raw">原始字符串.</param>
    /// <returns>归一化地址或 null.</returns>
    public static string? Normalize(string? raw)
    {
        return TryParse(raw, out var address, out _) ? address!.Address : null;
    }

    /// <inheritdoc/>
    public override string ToString() => this.Address;

    private static (string UserName, string Password) SplitUserInfo(string userInfo)
    {
        if (string.IsNullOrEmpty(userInfo))
        {
            return (string.Empty, string.Empty);
        }

        var separator = userInfo.IndexOf(':');
        if (separator < 0)
        {
            return (Uri.UnescapeDataString(userInfo), string.Empty);
        }

        return (
            Uri.UnescapeDataString(userInfo[..separator]),
            Uri.UnescapeDataString(userInfo[(separator + 1)..]));
    }
}
