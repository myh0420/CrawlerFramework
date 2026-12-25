using CrawlerFramework.CrawlerEntity.Storage;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// 钉住 blobs 根目录的取舍：显式配置优先，其次跟随显式配置的数据目录，两者都没表态才回到默认根.
/// 这条规则的现实意义是「只配 fileSystemPath 的部署，备份数据目录要能带走全部原始字节」。
/// </summary>
public sealed class BlobDirectoryResolverTests
{
    private static string DataPath => Path.Combine("var", "crawl-data");

    [Fact]
    public void ExplicitBlobDirectory_Wins()
    {
        var result = BlobDirectoryResolver.Resolve("custom-blobs", DataPath, "FileSystem");

        Assert.Equal("custom-blobs", result);
    }

    [Fact]
    public void NoBlobDirectory_ButExplicitDataPath_FollowsDataDirectory()
    {
        var result = BlobDirectoryResolver.Resolve(null, DataPath, "FileSystem");

        Assert.Equal(Path.Combine(DataPath, "blobs"), result);
    }

    [Fact]
    public void BlankBlobDirectory_TreatedAsUnset()
    {
        // 空串与空白在配置里很常见（JSON 里写了键但没填值），不能当成"显式配了一个空目录"
        Assert.Equal(Path.Combine(DataPath, "blobs"), BlobDirectoryResolver.Resolve(string.Empty, DataPath, "FileSystem"));
        Assert.Equal(Path.Combine(DataPath, "blobs"), BlobDirectoryResolver.Resolve("   ", DataPath, "FileSystem"));
    }

    [Fact]
    public void NeitherConfigured_ReturnsNullSoDefaultRootApplies()
    {
        // 返回 null 而不是拼一个相对路径：老部署的块都在默认根，这里不能悄悄换地方
        Assert.Null(BlobDirectoryResolver.Resolve(null, null, "FileSystem"));
        Assert.Null(BlobDirectoryResolver.Resolve("  ", "  ", "FileSystem"));
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("SQLite")]
    [InlineData("mysql")]
    [InlineData("mongodb")]
    [InlineData("Mongo")]
    public void DatabaseBackend_DoesNotBorrowFileSystemPath(string storageType)
    {
        // 这些后端的 fileSystemPath 不参与落盘，拿它拼 blobs 会凭空造一个没人用的目录
        Assert.Null(BlobDirectoryResolver.Resolve(null, DataPath, storageType));
    }

    [Fact]
    public void WhitespaceAroundPaths_IsTrimmed()
    {
        Assert.Equal("custom-blobs", BlobDirectoryResolver.Resolve("  custom-blobs  ", DataPath, "FileSystem"));
        Assert.Equal(Path.Combine(DataPath, "blobs"), BlobDirectoryResolver.Resolve(null, "  " + DataPath + "  ", "FileSystem"));
    }

    [Fact]
    public void EmptyStorageType_TreatedAsFileSystem()
    {
        // Storage:type 缺省时 Program 按 FileSystem 走，解析器必须给同一个结论
        Assert.True(BlobDirectoryResolver.UsesFileSystem(null));
        Assert.True(BlobDirectoryResolver.UsesFileSystem("  "));
        Assert.Equal(Path.Combine(DataPath, "blobs"), BlobDirectoryResolver.Resolve(null, DataPath, null));
    }

    [Fact]
    public void SubdirectoryName_IsBlobs()
    {
        // 存储层按相对路径记录 ContentFile，改这个子目录名等于让已写入的块全部失联
        Assert.Equal("blobs", BlobDirectoryResolver.BlobSubdirectoryName);
    }
}
