// <copyright file="ContentDuplicateTracker.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Dedup
{
    using System;
    using System.Collections.Concurrent;
    using System.Threading;

    /// <summary>
    /// 单次运行内的内容去重登记表：同一个内容指纹只认第一个 URL.
    /// </summary>
    /// <remarks>
    /// 只在一次运行内有效，不查历史库。这样做的取舍是明确的：
    /// 跨运行去重要对每一页多一次带索引的哈希查询，代价按页数线性增长；
    /// 而镜像页、打印版、标签页这类重复基本都出现在同一轮抓取里。
    /// 用完即弃也避免了一张会无限增长的内存表。
    /// 并发下用 <see cref="ConcurrentDictionary{TKey, TValue}.GetOrAdd(TKey, TValue)"/> 做原子认领：
    /// 两个线程同时抓到同样内容时，只有一个能成为"第一份"，另一个拿到已存在的 URL。
    /// </remarks>
    public sealed class ContentDuplicateTracker
    {
        private readonly ConcurrentDictionary<string, string> byFingerprint =
            new(StringComparer.OrdinalIgnoreCase);

        private int duplicateCount;

        /// <summary>
        /// Gets 本次运行里被判定为重复的页数.
        /// </summary>
        public int DuplicateCount => Volatile.Read(ref this.duplicateCount);

        /// <summary>
        /// Gets 已登记的指纹数量.
        /// </summary>
        public int FingerprintCount => this.byFingerprint.Count;

        /// <summary>
        /// 尝试登记一个内容指纹；已被别的 URL 占用时返回 false 并给出首个 URL.
        /// </summary>
        /// <param name="fingerprint">内容指纹（ContentSha256），为空表示没有指纹.</param>
        /// <param name="url">当前页面的 URL.</param>
        /// <param name="originalUrl">首个持有该指纹的 URL.</param>
        /// <returns>true 表示这是重复页；false 表示它是（或仍是）该指纹的第一份.</returns>
        public bool TryRegister(string? fingerprint, string url, out string? originalUrl)
        {
            originalUrl = null;
            if (string.IsNullOrWhiteSpace(fingerprint) || string.IsNullOrEmpty(url))
            {
                return false;
            }

            var owner = this.byFingerprint.GetOrAdd(fingerprint!, url);
            if (string.Equals(owner, url, StringComparison.Ordinal))
            {
                // 同一个 URL 再次抓到同样内容：这是更新，不是重复
                return false;
            }

            originalUrl = owner;
            Interlocked.Increment(ref this.duplicateCount);
            return true;
        }

        /// <summary>
        /// 清空登记表，准备下一次运行.
        /// </summary>
        public void Reset()
        {
            this.byFingerprint.Clear();
            Interlocked.Exchange(ref this.duplicateCount, 0);
        }
    }
}