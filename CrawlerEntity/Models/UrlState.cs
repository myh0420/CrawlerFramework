// <copyright file="UrlState.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerEntity.Models
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using CrawlerEntity.Enums;
    using CrawlerEntity.Models;

    /// <summary>
    /// Gets or sets URL状态.
    /// </summary>
    public class UrlState
    {
        /// <summary>
        /// Gets or sets URL.
        /// </summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 发现时间.
        /// </summary>
        public DateTime DiscoveredAt { get; set; }

        /// <summary>
        /// Gets or sets 处理时间.
        /// </summary>
        public DateTime? ProcessedAt { get; set; }

        /// <summary>
        /// Gets or sets HTTP状态码.
        /// </summary>
        public int StatusCode { get; set; }

        /// <summary>
        /// Gets or sets 内容长度.
        /// </summary>
        public long ContentLength { get; set; }

        /// <summary>
        /// Gets or sets 内容类型.
        /// </summary>
        public string ContentType { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 下载时间.
        /// </summary>
        public TimeSpan DownloadTime { get; set; }

        /// <summary>
        /// Gets or sets 错误消息.
        /// </summary>
        public string ErrorMessage { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 下载器给出的错误类型（可空，老数据没有该字段）.
        /// </summary>
        /// <remarks>
        /// 落盘它是为了让"429 限流"和"403 反爬"、"等响应头超时"和"读正文超时"
        /// 在读回来之后仍然分得开：只靠状态码 + 文案，429 会被算成反爬，
        /// 两种超时会被算成同一个桶。
        /// </remarks>
        public string? ErrorType { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether 本次抓取是否成功；老数据没有该字段时为 null.
        /// </summary>
        public bool? IsSuccess { get; set; }

        /// <summary>
        /// Gets or sets 服务端返回的 ETag（原样保存，含 <c>W/</c> 弱校验前缀）.
        /// </summary>
        /// <remarks>
        /// 存它是为了下次带 <c>If-None-Match</c> 做条件请求：内容没变时服务端回 304，
        /// 这一页就不用再下载正文、解析、重写存储。老数据没有该字段，缺失即"没有校验器"。
        /// </remarks>
        public string ETag { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 服务端返回的 Last-Modified（原样保存，直接可作 <c>If-Modified-Since</c>）.
        /// </summary>
        /// <remarks>ETag 缺失时退化为它；两者都没有就只能全量重抓。</remarks>
        public string LastModified { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 上次抓到的内容是否被截断.
        /// </summary>
        /// <remarks>
        /// 截断页不能带条件头：304 会让"只存了前半段"这件事永远修不回来。
        /// </remarks>
        public bool IsTruncated { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether 内容只有空壳（该渲染但没渲染出来）；
        /// 这类记录 HTTP 是成功的，统计上要和真失败分开计数.
        /// </summary>
        public bool IsContentInsufficient { get; set; }

        /// <summary>
        /// Gets or sets 重试次数.
        /// </summary>
        public object? RetryCount { get; set; }
    }
}
