using System.Security.Cryptography;
using System.Text;
using CrawlerFramework.CrawlerEntity.Storage;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// ContentBlobStore：按内容哈希落盘、去重、路径越界防护、断点分片提交。
/// </summary>
public sealed class ContentBlobStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "crawler-blob-tests", Guid.NewGuid().ToString("N"));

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
    public async Task WriteAsync_UsesContentHashAsFileName()
    {
        var store = new ContentBlobStore(this.root);
        var payload = Encoding.UTF8.GetBytes("<html><body>hello</body></html>");

        var info = await store.WriteAsync(payload, "text/html");

        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        Assert.Equal(expectedHash, info.Sha256);
        Assert.Equal(expectedHash[..2] + "/" + expectedHash + ".html", info.RelativePath);
        Assert.True(store.Exists(info.RelativePath));

        var onDisk = await File.ReadAllBytesAsync(store.GetFullPath(info.RelativePath));
        Assert.Equal(payload, onDisk);
    }

    [Fact]
    public async Task WriteAsync_SameContentTwice_KeepsSingleFile()
    {
        var store = new ContentBlobStore(this.root);
        var payload = Encoding.UTF8.GetBytes("duplicate me");

        var first = await store.WriteAsync(payload, "text/plain");
        var second = await store.WriteAsync(payload, "text/plain");

        Assert.Equal(first.RelativePath, second.RelativePath);
        Assert.Single(Directory.GetFiles(Path.Combine(this.root, first.RelativePath[..2])));
    }

    [Fact]
    public async Task WriteStreamAsync_ComputesHashWithoutFullBuffering()
    {
        var store = new ContentBlobStore(this.root);
        var payload = new byte[200_000];
        Random.Shared.NextBytes(payload);

        using var source = new MemoryStream(payload);
        var info = await store.WriteStreamAsync(source, "application/octet-stream");

        Assert.Equal(payload.Length, info.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), info.Sha256);
    }

    [Fact]
    public async Task GetFullPath_RejectsPathTraversal()
    {
        var store = new ContentBlobStore(this.root);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.ReadAllBytesAsync("../../etc/passwd"));
    }

    [Fact]
    public void TryGetResumeTicket_NullWhenNoPartial()
    {
        var store = new ContentBlobStore(this.root);
        Assert.Null(store.TryGetResumeTicket("https://example.com/big.bin"));
    }

    [Fact]
    public async Task PartialCommit_RoundTripsAndClearsScratch()
    {
        var store = new ContentBlobStore(this.root);
        const string url = "https://example.com/big.bin";
        var payload = new byte[120_000];
        Random.Shared.NextBytes(payload);

        var partPath = store.GetPartialFilePath(url);
        await File.WriteAllBytesAsync(partPath, payload);
        store.SaveResumeMetadata(url, "\"etag-1\"", null, payload.Length);

        var ticket = store.TryGetResumeTicket(url);
        Assert.NotNull(ticket);
        Assert.Equal(payload.Length, ticket!.Offset);
        Assert.Equal("\"etag-1\"", ticket.ETag);

        var info = await store.CommitPartialAsync(url, "application/octet-stream");

        Assert.Equal(payload.Length, info.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), info.Sha256);
        Assert.False(File.Exists(partPath));
        Assert.Null(store.TryGetResumeTicket(url));
        Assert.Equal(payload, await store.ReadAllBytesAsync(info.RelativePath));
    }

    [Fact]
    public void DiscardPartial_RemovesPartAndMeta()
    {
        var store = new ContentBlobStore(this.root);
        const string url = "https://example.com/x.bin";
        var partPath = store.GetPartialFilePath(url);
        File.WriteAllBytes(partPath, [1, 2, 3]);
        store.SaveResumeMetadata(url, "\"e\"", null, 3);

        store.DiscardPartial(url);

        Assert.False(File.Exists(partPath));
        Assert.Null(store.TryGetResumeTicket(url));
    }

    [Fact]
    public void CleanupStalePartials_RemovesOnlyExpiredOnes()
    {
        var store = new ContentBlobStore(this.root);
        var oldUrl = "https://example.com/old.bin";
        var freshUrl = "https://example.com/fresh.bin";

        var oldPart = store.GetPartialFilePath(oldUrl);
        File.WriteAllBytes(oldPart, [1, 2, 3]);
        File.SetLastWriteTimeUtc(oldPart, DateTime.UtcNow.AddDays(-3));

        var freshPart = store.GetPartialFilePath(freshUrl);
        File.WriteAllBytes(freshPart, [4, 5, 6]);

        var removed = store.CleanupStalePartials(TimeSpan.FromHours(24));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(oldPart));
        Assert.True(File.Exists(freshPart));
    }

    [Theory]
    [InlineData("text/html", true)]
    [InlineData("application/json", true)]
    [InlineData("image/png", false)]
    [InlineData("application/octet-stream", false)]
    [InlineData("video/mp4", false)]
    [InlineData(null, true)]
    public void IsTextual_ClassifiesMediaTypes(string? mediaType, bool expected)
    {
        Assert.Equal(expected, ContentBlobStore.IsTextual(mediaType));
    }
}