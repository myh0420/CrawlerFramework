// CrawlerStorage/ApiIndexRetentionFilter.cs

using System;
using System.Collections.Generic;
using System.Linq;
using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerStorage
{
    /// <summary>
    /// 重建索引时套用保留策略的过滤逻辑（三个后端共用一份口径）.
    /// </summary>
    /// <remarks>
    /// 单独抽出来是因为 <c>reindex</c> 是全量重建：如果重建不看保留策略，
    /// 刚被清理掉的条目会在下一次回填时全部回来，保留窗口就形同虚设。
    /// </remarks>
    public static class ApiIndexRetentionFilter
    {
        /// <summary>
        /// 按保留期与条数上限过滤待写入的索引条目.
        /// </summary>
        /// <param name="entries">待写入条目.</param>
        /// <param name="retention">保留参数；为 null 时全量保留.</param>
        /// <returns>保留后的条目，按抓取时间倒序.</returns>
        public static List<ApiResponseIndexEntry> Apply(
            IEnumerable<ApiResponseIndexEntry> entries,
            ApiIndexPruneOptions? retention)
        {
            ArgumentNullException.ThrowIfNull(entries);

            if (retention == null)
            {
                return entries.ToList();
            }

            var cutoff = retention.CutoffUtc.Kind == DateTimeKind.Utc
                ? retention.CutoffUtc
                : retention.CutoffUtc.ToUniversalTime();

            // CapturedAt 为默认值的条目按"时间未知"处理，和清理 SQL 里 CapturedAt IS NULL 一致
            var kept = entries
                .Where(entry => entry.CapturedAt != default && entry.CapturedAt.ToUniversalTime() >= cutoff)
                .OrderByDescending(entry => entry.CapturedAt)
                .ToList();

            if (retention.MaxEntries > 0 && kept.Count > retention.MaxEntries)
            {
                kept = kept.Take(retention.MaxEntries).ToList();
            }

            return kept;
        }
    }
}