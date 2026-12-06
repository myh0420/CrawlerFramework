// <copyright file="ApiResponseCollector.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerDownloader.Headless;

using System.Text;
using CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 后台 API 响应收集器：按资源类型、状态码和 Content-Type 过滤，并限制条数与单条长度。
/// 与 Playwright 解耦，便于单测。
/// </summary>
public sealed class ApiResponseCollector
{
    private readonly int maxResponses;

    private readonly int maxChars;

    private readonly List<CapturedApiResponse> captured = [];

    private readonly object gate = new ();

    /// <summary>
    /// Initializes a new instance of the <see cref="ApiResponseCollector"/> class.
    /// </summary>
    /// <param name="maxResponses">最多保留多少条响应。</param>
    /// <param name="maxChars">单条响应体最长保留多少字符。</param>
    public ApiResponseCollector(int maxResponses, int maxChars)
    {
        this.maxResponses = Math.Max(1, maxResponses);
        this.maxChars = Math.Max(256, maxChars);
    }

    /// <summary>
    /// Gets 已捕获的响应快照。
    /// </summary>
    public IReadOnlyList<CapturedApiResponse> Captured
    {
        get
        {
            lock (this.gate)
            {
                return this.captured.ToArray();
            }
        }
    }

    /// <summary>
    /// 是否值得读取响应体：只收 2xx、只收 XHR/fetch、只收 JSON。
    /// </summary>
    /// <param name="statusCode">状态码。</param>
    /// <param name="contentType">响应 Content-Type。</param>
    /// <param name="resourceType">Playwright 的请求资源类型。</param>
    /// <returns>是否候选。</returns>
    public static bool IsCandidate(int statusCode, string? contentType, string? resourceType)
    {
        if (statusCode is < 200 or >= 300)
        {
            return false;
        }

        if (!string.Equals(resourceType, "xhr", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(resourceType, "fetch", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrEmpty(contentType)
            && contentType.Contains("json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 尝试收录一条响应体。
    /// </summary>
    /// <param name="url">接口地址。</param>
    /// <param name="statusCode">状态码。</param>
    /// <param name="contentType">Content-Type。</param>
    /// <param name="body">响应体字节。</param>
    /// <returns>是否收录成功（达到条数上限或空响应时为 false）。</returns>
    public bool TryAdd(string url, int statusCode, string contentType, byte[]? body)
    {
        if (body == null || body.Length == 0)
        {
            return false;
        }

        lock (this.gate)
        {
            if (this.captured.Count >= this.maxResponses)
            {
                return false;
            }

            var text = Encoding.UTF8.GetString(body);
            var truncated = text.Length > this.maxChars;
            this.captured.Add(new CapturedApiResponse
            {
                Url = url,
                StatusCode = statusCode,
                ContentType = contentType,
                Body = truncated ? text.Substring(0, this.maxChars) : text,
                OriginalLength = text.Length,
                IsTruncated = truncated,
            });

            return true;
        }
    }
}