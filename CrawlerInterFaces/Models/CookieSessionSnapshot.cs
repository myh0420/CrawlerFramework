// <copyright file="CookieSessionSnapshot.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Models;

using System;
using System.Collections.Generic;

/// <summary>
/// 会话 Cookie 的只读快照（**不含 Cookie 值**）.
/// </summary>
/// <remarks>
/// 故意不带 value：调试"登录态还在不在"只需要看名字和过期时间，
/// 把凭据回显到 HTTP 响应里等于给监控页开了一个泄密口子。
/// </remarks>
public class CookieSessionSnapshot
{
    /// <summary>
    /// Gets or sets a value indicating whether 是否开启持久化.
    /// </summary>
    public bool PersistEnabled { get; set; }

    /// <summary>
    /// Gets or sets Cookie 文件路径（未开启持久化时为 null）.
    /// </summary>
    public string? CookieFile { get; set; }

    /// <summary>
    /// Gets or sets 主总数.
    /// </summary>
    public int HostCount { get; set; }

    /// <summary>
    /// Gets or sets Cookie 总数.
    /// </summary>
    public int CookieCount { get; set; }

    /// <summary>
    /// Gets or sets 上次落盘时间（UTC，从未落盘为 null）.
    /// </summary>
    public DateTime? LastSavedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets 上次从文件恢复的时间（UTC，未恢复为 null）.
    /// </summary>
    public DateTime? LastLoadedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets 启动时从配置文件注入的 Cookie 条数.
    /// </summary>
    public int SeededCount { get; set; }

    /// <summary>
    /// Gets or sets 按主机分组的 Cookie 元信息.
    /// </summary>
    public List<CookieSessionHost> Hosts { get; set; } = [];
}

/// <summary>
/// 单个主机的 Cookie 元信息.
/// </summary>
public class CookieSessionHost
{
    /// <summary>
    /// Gets or sets 主机名.
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 该主机下的 Cookie.
    /// </summary>
    public List<CookieSessionEntry> Cookies { get; set; } = [];
}

/// <summary>
/// 单条 Cookie 的元信息（**不含值**）.
/// </summary>
public class CookieSessionEntry
{
    /// <summary>
    /// Gets or sets Cookie 名.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 路径.
    /// </summary>
    public string Path { get; set; } = "/";

    /// <summary>
    /// Gets or sets 过期时间（UTC，会话 Cookie 为 null）.
    /// </summary>
    public DateTime? ExpiresAtUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 仅 HTTPS.
    /// </summary>
    public bool Secure { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether HttpOnly.
    /// </summary>
    public bool HttpOnly { get; set; }

    /// <summary>
    /// Gets or sets 值长度（用长度代替值，既能看出"是不是空壳"，又不泄密）.
    /// </summary>
    public int ValueLength { get; set; }
}
