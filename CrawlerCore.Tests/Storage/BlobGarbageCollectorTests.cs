using System.Text;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// BlobGarbageCollector：只删“记录不再引用”的内容块，dry-run 不落刀，零引用时默认拒绝执行。
/// </summary>
public sealed class BlobGarbageCollectorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "crawler-blob-gc", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.root))
            {
                Directory.Delete(this.root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响断言结果
        }
    }

    [Fact]
    public async Task CollectAsync_DeletesOnlyUnreferencedBlobs()
    {
        var store = new ContentBlobStore(this.root);
        var kept = await store.WriteAsync(Encoding.UTF8.GetBytes("still referenced"), "text/html");
        var orphan = await store.WriteAsync(Encoding.UTF8.GetBytes("nobody points here"), "text/html");

        var collector = new BlobGarbageCollector(new StubStorage([kept.RelativePath]), store);
        var result = await collector.CollectAsync(dryRun: false);

        Assert.Equal(2, result.TotalBlobs);
        Assert.Equal(1, result.ReferencedBlobs);
        Assert.Equal(1, result.OrphanBlobs);
        Assert.Equal(1, result.DeletedBlobs);
        Assert.True(store.Exists(kept.RelativePath));
        Assert.False(store.Exists(orphan.RelativePath));
    }

    [Fact]
    public async Task CollectAsync_DryRun_KeepsEverything()
    {
        var store = new ContentBlobStore(this.root);
        var orphan = await store.WriteAsync(Encoding.UTF8.GetBytes("orphan"), "text/html");

        var collector = new BlobGarbageCollector(new StubStorage([]), store);
        var result = await collector.CollectAsync(dryRun: true);

        Assert.Equal(1, result.OrphanBlobs);
        Assert.Equal(0, result.DeletedBlobs);
        Assert.Equal(0L, result.DeletedBytes);
        Assert.True(result.DryRun);
        Assert.True(store.Exists(orphan.RelativePath));
    }

    [Fact]
    public async Task CollectAsync_NoReferencesWithoutForce_RefusesToDelete()
    {
        var store = new ContentBlobStore(this.root);
        var blob = await store.WriteAsync(Encoding.UTF8.GetBytes("would be wiped"), "text/html");

        var collector = new BlobGarbageCollector(new StubStorage([]), store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => collector.CollectAsync(dryRun: false));
        Assert.True(store.Exists(blob.RelativePath));
    }

    [Fact]
    public async Task CollectAsync_NoReferencesWithForce_DeletesAll()
    {
        var store = new ContentBlobStore(this.root);
        var blob = await store.WriteAsync(Encoding.UTF8.GetBytes("wipe me"), "text/html");

        var collector = new BlobGarbageCollector(new StubStorage([]), store);
        var result = await collector.CollectAsync(dryRun: false, allowEmptyReferenceSet: true);

        Assert.Equal(1, result.DeletedBlobs);
        Assert.False(store.Exists(blob.RelativePath));
    }

    [Fact]
    public async Task CollectAsync_MatchesReferencesRecordedWithBackslash()
    {
        var store = new ContentBlobStore(this.root);
        var kept = await store.WriteAsync(Encoding.UTF8.GetBytes("windows style reference"), "text/html");

        // 历史记录里可能存成反斜杠（Windows 下拼 Path.Combine 的产物），比对前必须归一
        var windowsStyle = kept.RelativePath.Replace('/', '\\');
        var collector = new BlobGarbageCollector(new StubStorage([windowsStyle]), store);
        var result = await collector.CollectAsync(dryRun: false);

        Assert.Equal(0, result.DeletedBlobs);
        Assert.True(store.Exists(kept.RelativePath));
    }

    [Fact]
    public async Task CollectAsync_RemovesEmptiedShardDirectory()
    {
        var store = new ContentBlobStore(this.root);
        var orphan = await store.WriteAsync(Encoding.UTF8.GetBytes("only one in this shard"), "text/html");
        var shardDirectory = Path.GetDirectoryName(store.GetFullPath(orphan.RelativePath))!;
        Assert.True(Directory.Exists(shardDirectory));

        var collector = new BlobGarbageCollector(new StubStorage([]), store);
        await collector.CollectAsync(dryRun: false, allowEmptyReferenceSet: true);

        Assert.False(Directory.Exists(shardDirectory));
        Assert.True(Directory.Exists(store.RootDirectory));
    }

    [Fact]
    public async Task CollectAsync_ReportsDeletingBytes()
    {
        var store = new ContentBlobStore(this.root);
        var payload = Encoding.UTF8.GetBytes(new string('x', 4096));
        await store.WriteAsync(payload, "text/plain");

        var collector = new BlobGarbageCollector(new StubStorage([]), store);
        var result = await collector.CollectAsync(dryRun: false, allowEmptyReferenceSet: true);

        Assert.Equal(payload.Length, result.DeletedBytes);
    }

    /// <summary>
    /// 只需要“被引用路径”这一个行为的存储替身。
    /// </summary>
    private sealed class StubStorage(IReadOnlyCollection<string> referenced) : IStorageProvider
    {
        public string Name => "stub";

        public bool IsInitialized => true;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task ShutdownAsync() => Task.CompletedTask;

        public Task SaveAsync(CrawlResult result) => throw new NotSupportedException();

        public Task BatchSaveAsync(List<CrawlResult> results) => throw new NotSupportedException();

        public Task<IEnumerable<CrawlResult>> GetByDomainAsync(string domain, int limit = 100) => throw new NotSupportedException();

        public Task<CrawlResult?> GetByUrlAsync(string url) => throw new NotSupportedException();

        public Task<long> GetTotalCountAsync() => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string url) => throw new NotSupportedException();

        public Task<CrawlStatistics> GetStatisticsAsync() => throw new NotSupportedException();

        public Task SaveStatisticsAsync(CrawlStatistics statistics) => throw new NotSupportedException();

        public Task ClearAllAsync() => throw new NotSupportedException();

        public Task BackupAsync(string backupPath) => throw new NotSupportedException();

        public Task<IReadOnlyCollection<string>> GetReferencedContentFilesAsync() => Task.FromResult(referenced);

        public Task<IReadOnlyList<CrawlResult>> GetRecentAsync(int offset, int limit, bool onlyFailures = false)
            => throw new NotSupportedException();

        public Task<CrawlErrorSummary> GetErrorSummaryAsync() => throw new NotSupportedException();
    }
}