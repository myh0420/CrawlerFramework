namespace CrawlerFramework.CrawlerCore.Tests.Diagnostics;

using CrawlerFramework.CrawlerCore.Diagnostics;
using Xunit;

/// <summary>
/// 存储读失败判定：I/O 与超时类可降级成 503，代码缺陷类必须仍走 500.
/// </summary>
public class StorageReadFailureTests
{
    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(DirectoryNotFoundException))]
    [InlineData(typeof(PathTooLongException))]
    [InlineData(typeof(TimeoutException))]
    public void IsReadFailure_TrueForIoAndTimeout(Type exceptionType)
    {
        var ex = (Exception)Activator.CreateInstance(exceptionType, "boom")!;

        Assert.True(StorageReadFailure.IsReadFailure(ex));
    }

    [Fact]
    public void IsReadFailure_TrueForPlainIo()
    {
        Assert.True(StorageReadFailure.IsReadFailure(new IOException("sharing violation")));
    }

    [Theory]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NullReferenceException))]
    public void IsReadFailure_FalseForCodeDefects(Type exceptionType)
    {
        var ex = (Exception)Activator.CreateInstance(exceptionType, "boom")!;

        // 400/500 不能被降级成"稍后重试"：代码缺陷重试一百次还是同一个缺陷
        Assert.False(StorageReadFailure.IsReadFailure(ex));
    }

    [Fact]
    public void Note_DoesNotContainPathOrBackendName()
    {
        // 降级文案会直接出现在面板上，不能带路径（第 74/75 项的口径）。
        // 注意"/"本身是中文里的并列分隔符（"磁盘/权限"），所以只挡路径形态，不挡斜杠。
        Assert.DoesNotContain(":\\", StorageReadFailure.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("\\\\", StorageReadFailure.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("Users", StorageReadFailure.Note, StringComparison.Ordinal);
        Assert.DoesNotContain("CrawlerFramework", StorageReadFailure.Note, StringComparison.Ordinal);
    }
}
