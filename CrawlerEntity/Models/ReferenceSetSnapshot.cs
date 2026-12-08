// <copyright file="ReferenceSetSnapshot.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models
{
    /// <summary>
    /// 一次“被记录引用的内容块路径”枚举的结果，带“这份引用集可不可信”的元信息.
    /// </summary>
    /// <remarks>
    /// <para>单纯返回一个路径集合是不够的：文件后端逐条读结果 JSON，单条读失败只记一条日志就跳过，
    /// 调用方拿到的是一个“看起来正常、实际缺了几条”的集合。按这个集合做差集删 blob，
    /// 缺的那几条记录引用着的文件就会被当成孤儿删掉——而 blob 不可回滚。</para>
    /// <para>所以要把“扫了几条、几条读不出来”一起带出来，让调用方能拒绝执行。</para>
    /// </remarks>
    public sealed class ReferenceSetSnapshot
    {
        /// <summary>Gets 被记录引用过的内容块相对路径（已去重）.</summary>
        public IReadOnlyCollection<string> Paths { get; init; } = Array.Empty<string>();

        /// <summary>
        /// Gets 扫过的记录条数；<c>-1</c> 表示后端不报告这个数字（例如一条 SQL 就取全集的实现）.
        /// </summary>
        public int RecordsScanned { get; init; }

        /// <summary>Gets 读取失败、因而其引用没能计入的记录条数.</summary>
        public int RecordsUnreadable { get; init; }

        /// <summary>Gets 读取失败的明细（最多保留若干条，避免日志被刷屏）.</summary>
        public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

        /// <summary>Gets a value indicating whether 这份引用集是否完整（没有任何记录读取失败）.</summary>
        public bool IsComplete => this.RecordsUnreadable == 0;

        /// <summary>
        /// 用一份已知完整的路径集合构造快照（后端报告不了扫描数量时用）.
        /// </summary>
        /// <param name="paths">被引用的路径集合.</param>
        /// <returns>快照.</returns>
        public static ReferenceSetSnapshot FromPaths(IReadOnlyCollection<string> paths)
        {
            return new ReferenceSetSnapshot
            {
                Paths = paths ?? throw new ArgumentNullException(nameof(paths)),
                RecordsScanned = -1,
            };
        }
    }
}