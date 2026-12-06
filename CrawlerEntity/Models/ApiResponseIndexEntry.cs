// <copyright file="ApiResponseIndexEntry.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 后台 API 捕获的跨页索引条目：一条记录 = 某页面在某次渲染里抓到的一个接口.
/// </summary>
/// <remarks>
/// 只放检索需要的字段，响应体仍留在该页面的 content 文件里，避免索引文件被大 JSON 撑爆.
/// </remarks>
public sealed class ApiResponseIndexEntry
{
    /// <summary>
    /// Gets or sets 抓到该接口的页面地址.
    /// </summary>
    public string PageUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 接口地址.
    /// </summary>
    public string ApiUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets HTTP 状态码.
    /// </summary>
    public int StatusCode { get; set; }

    /// <summary>
    /// Gets or sets 响应 Content-Type.
    /// </summary>
    public string ContentType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 原始响应字符数（截断前）.
    /// </summary>
    public int OriginalLength { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 响应体是否被截断.
    /// </summary>
    public bool IsTruncated { get; set; }

    /// <summary>
    /// Gets or sets 抓取时间（UTC）.
    /// </summary>
    public DateTime CapturedAt { get; set; }
}