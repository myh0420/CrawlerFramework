using CrawlerFramework.CrawlerStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// 钉住"建目录失败不要挂在构造函数上"这条：构造期抛异常会被 DI 当成解析失败，
/// 宿主启动时同步解析存储（<c>BlobGarbageCollector</c> 的工厂、三个 HostedService 的构造函数都注入
/// <c>IStorageProvider</c>）→ 异常冒到 <c>Main</c> → 进程退出，面板连 503 都收不到。
/// 失败必须延后到 <c>InitializeAsync</c>，由 <c>StorageStartupBootstrap</c> 接住标成 Failed。
/// </summary>
public sealed class FileSystemStorageDeferredInitTests
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"crawler-fs-blocked-{Guid.NewGuid():N}");

    [Fact]
    public void Constructor_PathOccupiedByFile_DoesNotThrow()
    {
        // 修前现场：用一个已存在的文件路径当存储目录，构造函数里的 EnsureDirectories 抛
        // IOException: Cannot create ... because a file or directory with the same name already exists
        File.WriteAllText(this.root, "occupied");
        try
        {
            var ex = Record.Exception(() => new FileSystemStorage(this.root, NullLogger<FileSystemStorage>.Instance));
            Assert.Null(ex);
        }
        finally
        {
            File.Delete(this.root);
        }
    }

    [Fact]
    public async Task InitializeAsync_PathOccupiedByFile_ThrowsIOException()
    {
        // 构造不抛不等于吞掉故障：真正建不出来的时候，初始化必须如实失败
        File.WriteAllText(this.root, "occupied");
        try
        {
            var storage = new FileSystemStorage(this.root, NullLogger<FileSystemStorage>.Instance);
            await Assert.ThrowsAnyAsync<IOException>(() => storage.InitializeAsync());
        }
        finally
        {
            File.Delete(this.root);
        }
    }

    [Fact]
    public async Task InitializeAsync_PathFreedAfterConstruction_Succeeds()
    {
        // 构造时被占、启动前被腾出来（人工改目录、挂载恢复）：重试一次就转 Ready，不必重启进程
        File.WriteAllText(this.root, "occupied");
        try
        {
            var storage = new FileSystemStorage(this.root, NullLogger<FileSystemStorage>.Instance);
            File.Delete(this.root);

            await storage.InitializeAsync();

            Assert.True(Directory.Exists(this.root));
            Assert.True(Directory.Exists(Path.Combine(this.root, "content")));
        }
        finally
        {
            if (File.Exists(this.root))
            {
                File.Delete(this.root);
            }

            if (Directory.Exists(this.root))
            {
                Directory.Delete(this.root, recursive: true);
            }
        }
    }
}
