// <copyright file="CapturedApiResponse.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 渲染过程中捕获到的一条后台 API 响应（XHR / fetch 的 JSON）。
/// </summary>
public sealed class CapturedApiResponse
{
    /// <summary>
    /// Gets or sets 接口地址。
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets HTTP 状态码。
    /// </summary>
    public int StatusCode { get; set; }

    /// <summary>
    /// Gets or sets 响应 Content-Type。
    /// </summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 响应体文本（超出上限时已截断）。
    /// </summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 原始响应字符数，截断前。
    /// </summary>
    public int OriginalLength { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 是否因超过上限被截断。
    /// </summary>
    public bool IsTruncated { get; set; }
}