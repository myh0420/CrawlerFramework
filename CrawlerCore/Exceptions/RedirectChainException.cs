// <copyright file="RedirectChainException.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Exceptions
{
    using System;

    /// <summary>
    /// 重定向链本身不成立（跳数超限 / 缺 Location / 协议不允许 / https→http 降级）时抛出的异常.
    /// </summary>
    /// <remarks>
    /// 单独一个类型是为了让调用方能识别"这条链再打一次也是同样的结果"：
    /// 同一个 302 循环重试三次仍然是循环，白打十几请求；引擎侧也据此不排队重试。
    /// </remarks>
    public class RedirectChainException : DownloadException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="RedirectChainException"/> class.
        /// </summary>
        /// <param name="url">本次请求的起始地址.</param>
        /// <param name="message">错误消息（含链上地址，便于人工追）.</param>
        /// <param name="statusCode">出问题那一跳的状态码.</param>
        /// <param name="innerException">内部异常.</param>
        public RedirectChainException(
            string url,
            string message,
            int? statusCode = null,
            Exception? innerException = null)
            : base(url, message, statusCode, innerException)
        {
        }
    }
}
