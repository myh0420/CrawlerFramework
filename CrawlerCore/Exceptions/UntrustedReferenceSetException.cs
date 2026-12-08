// <copyright file="UntrustedReferenceSetException.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Exceptions
{
    using System;
    using System.Collections.Generic;
    using CrawlerFramework.CrawlerEntity.Enums;

    /// <summary>
    /// 引用集不可信，拒绝执行破坏性删除.
    /// </summary>
    /// <remarks>
    /// <para>继承 <see cref="InvalidOperationException"/>：调用方（CLI / 后台任务 / 端点）原本就把这一类
    /// 当成“保护性拒绝”处理，加这个类型是为了让它们能区分“为空”和“残缺”两种原因，给出不同的修法。</para>
    /// </remarks>
    public sealed class UntrustedReferenceSetException : InvalidOperationException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="UntrustedReferenceSetException"/> class.
        /// </summary>
        /// <param name="reason">不可信的原因.</param>
        /// <param name="message">给操作者看的中文说明.</param>
        /// <param name="recordsScanned">扫过的记录条数（-1 表示后端不报告）.</param>
        /// <param name="recordsUnreadable">读取失败的记录条数.</param>
        /// <param name="errors">读取失败的明细.</param>
        public UntrustedReferenceSetException(
            UntrustedReferenceSetReason reason,
            string message,
            int recordsScanned,
            int recordsUnreadable,
            IReadOnlyList<string> errors)
            : base(message)
        {
            this.Reason = reason;
            this.RecordsScanned = recordsScanned;
            this.RecordsUnreadable = recordsUnreadable;
            this.Errors = errors ?? Array.Empty<string>();
        }

        /// <summary>Gets 不可信的原因.</summary>
        public UntrustedReferenceSetReason Reason { get; }

        /// <summary>Gets 扫过的记录条数（-1 表示后端不报告）.</summary>
        public int RecordsScanned { get; }

        /// <summary>Gets 读取失败的记录条数.</summary>
        public int RecordsUnreadable { get; }

        /// <summary>Gets 读取失败的明细.</summary>
        public IReadOnlyList<string> Errors { get; }
    }
}