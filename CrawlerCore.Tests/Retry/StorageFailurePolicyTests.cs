using System.IO;
using CrawlerFramework.CrawlerCore.Retry;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Retry;

/// <summary>
/// 存储失败的可重投判定：确定性失败必须进死信，瞬时故障必须留重投机会。
/// </summary>
public sealed class StorageFailurePolicyTests
{
    [Fact]
    public void UnauthorizedAccess_IsPermanent()
    {
        // 权限拒绝：同一份 ACL 下重试一百次也是一样的结果
        Assert.False(StorageFailurePolicy.IsRetryable(new UnauthorizedAccessException("denied")));
        Assert.Equal("permanent", StorageFailurePolicy.Describe(new UnauthorizedAccessException("denied")));
    }

    [Fact]
    public void DirectoryNotFound_IsPermanent()
    {
        Assert.False(StorageFailurePolicy.IsRetryable(new DirectoryNotFoundException("missing")));
    }

    [Fact]
    public void DiskFullIOException_IsPermanent_AndSaysSo()
    {
        var ex = new IOException("There is not enough space on the disk.")
        {
            HResult = unchecked((int)0x80070070),
        };

        Assert.False(StorageFailurePolicy.IsRetryable(ex));

        // 磁盘满要单独说明，否则日志里只看到 IOException 分不清是"满了"还是"抖了一下"
        Assert.Equal("permanent: disk full", StorageFailurePolicy.Describe(ex));
    }

    [Fact]
    public void GenericIOException_IsTransient()
    {
        // 句柄被占、网络盘抖动：等一会儿可能就好
        Assert.True(StorageFailurePolicy.IsRetryable(new IOException("sharing violation")));
        Assert.Equal("transient", StorageFailurePolicy.Describe(new IOException("sharing violation")));
    }

    [Fact]
    public void TimeoutException_IsTransient()
    {
        Assert.True(StorageFailurePolicy.IsRetryable(new TimeoutException("backend timeout")));
    }

    [Fact]
    public void UnknownException_IsTransient_SoPagesAreNotDropped()
    {
        // 没预料到的异常类型宁可多试一次，由调度器预算兜住；直接把页面丢掉更糟
        Assert.True(StorageFailurePolicy.IsRetryable(new InvalidOperationException("???")));
        Assert.True(StorageFailurePolicy.IsRetryable(new InvalidDataException("bad payload")));
    }
}
