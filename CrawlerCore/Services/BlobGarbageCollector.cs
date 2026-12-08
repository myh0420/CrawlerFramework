// <copyright file="BlobGarbageCollector.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services
{
    using CrawlerFramework.CrawlerCore.Exceptions;
    using CrawlerFramework.CrawlerEntity.Enums;
    using CrawlerFramework.CrawlerEntity.Models;
    using CrawlerFramework.CrawlerEntity.Storage;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 内容块垃圾回收：把存储记录已不再引用的 blob 文件从磁盘删掉.
    /// </summary>
    /// <remarks>
    /// 只按“记录里有没有引用”判定，不做引用计数增量维护：blob 是内容寻址的，
    /// 同内容天然去重，多一条引用并不多一个文件，所以按引用集合做离线回收足够，
    /// 也不会因为并发写记录和写文件之间的窗口把还在用的文件删掉——GC 与爬取不应同时跑。
    /// </remarks>
    public sealed class BlobGarbageCollector
    {
        private readonly IStorageProvider storage;
        private readonly ContentBlobStore blobStore;
        private readonly ILogger<BlobGarbageCollector>? logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="BlobGarbageCollector"/> class.
        /// </summary>
        /// <param name="storage">存储提供者，用于读取被引用的内容块路径.</param>
        /// <param name="blobStore">内容块仓库，用于枚举与删除磁盘上的文件.</param>
        /// <param name="logger">日志.</param>
        public BlobGarbageCollector(
            IStorageProvider storage,
            ContentBlobStore blobStore,
            ILogger<BlobGarbageCollector>? logger = null)
        {
            this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
            this.blobStore = blobStore ?? throw new ArgumentNullException(nameof(blobStore));
            this.logger = logger;
        }

        /// <summary>
        /// 执行一次回收.
        /// </summary>
        /// <param name="dryRun">只统计不删除.</param>
        /// <param name="allowEmptyReferenceSet">
        /// 允许在“引用集不可信”的情况下也执行删除。默认 false。
        /// 不可信有两种：一条引用都没读到（连错库/选错后端），以及有记录读不出来导致引用集残缺
        /// （文件后端逐条读 JSON，坏文件会被跳过）。两种情况下删文件都可能删掉还在用的内容，必须先由人确认。
        /// </param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>回收结果.</returns>
        public async Task<BlobGarbageCollectionResult> CollectAsync(
            bool dryRun,
            bool allowEmptyReferenceSet = false,
            CancellationToken cancellationToken = default)
        {
            var snapshot = await this.CollectReferenceSetAsync(cancellationToken).ConfigureAwait(false);
            var referencedSet = new HashSet<string>(
                snapshot.Paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize),
                StringComparer.OrdinalIgnoreCase);

            var blobs = this.blobStore.EnumerateBlobs();
            var errors = new List<string>();
            var deleted = 0;
            var deletedBytes = 0L;
            var orphans = 0;
            var referencedCount = 0;

            // 残缺的引用集比“空的引用集”更危险：它看起来有数据，实际漏了几条，
            // 按它做差集等于把“没读到的那几条记录所引用的文件”判成孤儿。
            if (!snapshot.IsComplete && !allowEmptyReferenceSet && !dryRun)
            {
                throw new UntrustedReferenceSetException(
                    UntrustedReferenceSetReason.PartialRead,
                    $"有 {snapshot.RecordsUnreadable}/{snapshot.RecordsScanned} 条记录读取失败，引用集可能不完整；" +
                    "按残缺集合做差集会删掉这些记录仍在引用的内容块。" +
                    "请先修好坏文件（或把它们移出 content 目录）后重试；确认要带着残缺集合继续，请显式放行（CLI: --force；端点: allowEmptyReferenceSet=true + confirmToken）。",
                    snapshot.RecordsScanned,
                    snapshot.RecordsUnreadable,
                    snapshot.Errors);
            }

            if (referencedSet.Count == 0 && blobs.Count > 0 && !allowEmptyReferenceSet && !dryRun)
            {
                throw new UntrustedReferenceSetException(
                    UntrustedReferenceSetReason.Empty,
                    $"存储里没有任何 ContentFile 引用，但磁盘上有 {blobs.Count} 个内容块。" +
                    "这通常意味着连错了库/选错了存储后端；如确认要清空，请显式放行（CLI: --force；端点: allowEmptyReferenceSet=true + confirmToken）。",
                    snapshot.RecordsScanned,
                    0,
                    Array.Empty<string>());
            }

            foreach (var blob in blobs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (referencedSet.Contains(Normalize(blob.RelativePath)))
                {
                    referencedCount++;
                    continue;
                }

                orphans++;
                if (dryRun)
                {
                    continue;
                }

                try
                {
                    var fullPath = this.blobStore.GetFullPath(blob.RelativePath);
                    if (File.Exists(fullPath))
                    {
                        File.Delete(fullPath);
                    }

                    deleted++;
                    deletedBytes += blob.Length;
                    this.TryRemoveEmptyParent(fullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{blob.RelativePath}: {ex.Message}");
                    this.logger?.LogWarning(ex, "删除孤儿内容块失败 {Path}", blob.RelativePath);
                }
            }

            var result = new BlobGarbageCollectionResult
            {
                TotalBlobs = blobs.Count,
                ReferencedBlobs = referencedCount,
                DeletedBlobs = deleted,
                DeletedBytes = deletedBytes,
                OrphanBlobs = orphans,
                Errors = errors,
                DryRun = dryRun,
                RecordsScanned = snapshot.RecordsScanned,
                RecordsUnreadable = snapshot.RecordsUnreadable,
                ReferenceSetComplete = snapshot.IsComplete,
            };

            this.logger?.LogInformation(
                "blob GC 完成：总 {Total}，被引用 {Referenced}，孤儿 {Orphan}，删除 {Deleted}（{Bytes} 字节），失败 {Failed}",
                result.TotalBlobs,
                result.ReferencedBlobs,
                result.OrphanBlobs,
                result.DeletedBlobs,
                result.DeletedBytes,
                result.Errors.Count);

            return result;
        }

        private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('.', '/');

        /// <summary>
        /// 取一份引用集快照：后端能报告诊断信息就用它，否则退化成只有路径（按完整处理）.
        /// </summary>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>引用集快照.</returns>
        private async Task<ReferenceSetSnapshot> CollectReferenceSetAsync(CancellationToken cancellationToken)
        {
            if (this.storage is IReferenceSetDiagnostics diagnostic)
            {
                return await diagnostic.CollectReferenceSetAsync(cancellationToken).ConfigureAwait(false);
            }

            var paths = await this.storage.GetReferencedContentFilesAsync().ConfigureAwait(false);
            return ReferenceSetSnapshot.FromPaths(paths);
        }

        private void TryRemoveEmptyParent(string fullPath)
        {
            try
            {
                var parent = Path.GetDirectoryName(fullPath);
                if (parent != null
                    && Directory.Exists(parent)
                    && !Directory.EnumerateFileSystemEntries(parent).Any()
                    && !string.Equals(
                        Path.GetFullPath(parent),
                        Path.GetFullPath(this.blobStore.RootDirectory),
                        StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(parent);
                }
            }
            catch (IOException)
            {
                // 目录里刚好又进了文件，留着即可
            }
        }
    }
}