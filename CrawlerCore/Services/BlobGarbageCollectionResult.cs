// <copyright file="BlobGarbageCollectionResult.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services
{
    /// <summary>
    /// 一次 blob 垃圾回收的结果.
    /// </summary>
    public sealed class BlobGarbageCollectionResult
    {
        /// <summary>Gets 磁盘上的内容块总数.</summary>
        public int TotalBlobs { get; init; }

        /// <summary>Gets 被数据库记录引用的内容块数量.</summary>
        public int ReferencedBlobs { get; init; }

        /// <summary>Gets 实际删除的内容块数量（dry-run 时为 0）.</summary>
        public int DeletedBlobs { get; init; }

        /// <summary>Gets 实际删除的字节数（dry-run 时为 0）.</summary>
        public long DeletedBytes { get; init; }

        /// <summary>Gets 判定为孤儿的内容块数量（dry-run 时等于本应删除的数量）.</summary>
        public int OrphanBlobs { get; init; }

        /// <summary>Gets 删除失败的条目.</summary>
        public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

        /// <summary>Gets a value indicating whether 本次是试运行.</summary>
        public bool DryRun { get; init; }
    }
}