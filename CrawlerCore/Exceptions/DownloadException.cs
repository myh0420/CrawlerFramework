// <copyright file="DownloadException.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Exceptions
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// 下载异常.
    /// </summary>
    public class DownloadException : CrawlerException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="DownloadException"/> class.
        /// 创建一个新的下载异常实例.
        /// </summary>
        /// <param name="url">目标URL.</param>
        /// <param name="message">错误消息.</param>
        /// <param name="statusCode">HTTP状态码.</param>
        /// <param name="innerException">内部异常.</param>
        public DownloadException(
            string url,
            string message,
            int? statusCode = null,
            Exception? innerException = null)
            : base(message, "DOWNLOAD_ERROR", new Dictionary<string, object> { { "Url", url } }, innerException)
        {
            this.Url = url;
            this.StatusCode = statusCode;
            if (statusCode.HasValue)
            {
                this.Details["StatusCode"] = statusCode.Value;
            }
        }

        /// <summary>
        /// Gets 目标URL.
        /// </summary>
        public string Url { get; }

        /// <summary>
        /// Gets hTTP状态码.
        /// </summary>
        public int? StatusCode { get; }

        /// <summary>
        /// Gets or sets 服务端在 <c>Retry-After</c> 里要求的等待秒数，没有该头则为 null。
        /// </summary>
        /// <remarks>
        /// 放在异常上是因为"429 重试"这一段是异常驱动的：状态码不是 2xx 时
        /// <c>DownloadInternalAsync</c> 直接抛 <see cref="DownloadException"/>，
        /// 响应对象在那个时刻就被 <c>finally</c> 释放了。不在这里带上，这个头就永远丢了。
        /// </remarks>
        public double? RetryAfterSeconds { get; set; }
    }
}