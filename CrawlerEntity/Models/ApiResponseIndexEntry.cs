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
    /// Gets or sets 响应体摘要（空白折叠后取前若干字符，仅用于检索，不是完整响应）.
    /// </summary>
    /// <remarks>
    /// 只存摘要而不是整段响应，是为了让索引保持"可 grep 的小文件"：
    /// 完整响应仍在该页面的 content 文件里，按 PageUrl + ApiUrl 回查即可。
    /// 旧版本写下的索引行没有这个字段，反序列化后为空字符串，按 URL 检索不受影响.
    /// </remarks>
    public string BodySnippet { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 抓取时间（UTC）.
    /// </summary>
    public DateTime CapturedAt { get; set; }
}