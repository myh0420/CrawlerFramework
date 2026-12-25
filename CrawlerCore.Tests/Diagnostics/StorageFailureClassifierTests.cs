namespace CrawlerFramework.CrawlerCore.Tests.Diagnostics;

using System.Data.Common;
using CrawlerFramework.CrawlerCore.Diagnostics;
using CrawlerFramework.CrawlerCore.Retry;
using Xunit;

/// <summary>
/// 存储故障判定表：读侧 503 降级与写侧重投判定必须给出同一个结论.
/// </summary>
public class StorageFailureClassifierTests
{
    /// <summary>
    /// 数据库驱动的可重试异常代表：MySQL 抛 <c>MySqlException</c>，Mongo 抛 <c>MongoException</c>，
    /// 共同基类是 <see cref="DbException"/>.
    /// </summary>
    private static readonly DbException DbDown = new FakeDbException("server has gone away");

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(DirectoryNotFoundException))]
    [InlineData(typeof(PathTooLongException))]
    [InlineData(typeof(NotSupportedException))]
    public void Classify_Deterministic_ForConfigurationFaults(Type exceptionType)
    {
        var ex = (Exception)Activator.CreateInstance(exceptionType, "boom")!;

        Assert.Equal(StorageFailureKind.Deterministic, StorageFailureClassifier.Classify(ex));
        Assert.False(StorageFailureClassifier.IsRetryable(ex));

        // 是存储故障（可以降级成 503），但不可重试（不该带 Retry-After）
        Assert.True(StorageFailureClassifier.IsStorageFault(ex));
    }

    [Fact]
    public void Classify_Deterministic_ForDiskFull()
    {
        var ex = new IOException("There is not enough space on the disk", unchecked((int)0x80070070));

        Assert.Equal(StorageFailureKind.Deterministic, StorageFailureClassifier.Classify(ex));
        Assert.False(StorageFailureClassifier.IsRetryable(ex));
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    public void Classify_Transient_ForTimeouts(Type exceptionType)
    {
        var ex = (Exception)Activator.CreateInstance(exceptionType, "boom")!;

        Assert.Equal(StorageFailureKind.Transient, StorageFailureClassifier.Classify(ex));
        Assert.True(StorageFailureClassifier.IsRetryable(ex));
    }

    [Fact]
    public void Classify_Transient_ForPlainIo()
    {
        Assert.Equal(StorageFailureKind.Transient, StorageFailureClassifier.Classify(new IOException("sharing violation")));
    }

    [Fact]
    public void Classify_Transient_ForDbException()
    {
        // 第 78 项的核心缺口：以前 DbException 不在白名单，MySQL/Mongo 断连时读端点仍答 500，
        // 而 500 的意思是"代码有 bug"，会把排障方向带偏
        Assert.Equal(StorageFailureKind.Transient, StorageFailureClassifier.Classify(DbDown));
        Assert.True(StorageFailureClassifier.IsStorageFault(DbDown));
        Assert.True(StorageFailureClassifier.IsRetryable(DbDown));
    }

    [Theory]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NullReferenceException))]
    [InlineData(typeof(IndexOutOfRangeException))]
    public void Classify_Defect_ForCodeBugs(Type exceptionType)
    {
        var ex = (Exception)Activator.CreateInstance(exceptionType, "boom")!;

        Assert.Equal(StorageFailureKind.Defect, StorageFailureClassifier.Classify(ex));

        // 不是存储故障 → 不能降级成 503"稍后重试"，要老实报 500
        Assert.False(StorageFailureClassifier.IsStorageFault(ex));
    }

    [Fact]
    public void ReadSideAndWriteSide_AgreeOnDeterministic()
    {
        // 第 78 项之前：写侧说"永久失败"、读侧说"稍后重试" —— 同一个现场两个答案
        var ex = new UnauthorizedAccessException("denied");

        Assert.False(StorageReadFailure.IsRetryable(ex));
        Assert.False(StorageFailurePolicy.IsRetryable(ex));
    }

    [Fact]
    public void ReadSideAndWriteSide_AgreeOnTransient()
    {
        Assert.True(StorageReadFailure.IsRetryable(new IOException("pipe broken")));
        Assert.True(StorageFailurePolicy.IsRetryable(new IOException("pipe broken")));
    }

    [Fact]
    public void WriteSideStillRetriesUnknownExceptions()
    {
        // 写侧保留"宁可多试一次由预算兜住"的取舍：未知/疑似缺陷仍可重投，避免丢页。
        // 读侧则相反（Defect 不能降级），两边只在"确定性故障"上必须一致。
        var nre = new NullReferenceException("boom");

        Assert.True(StorageFailurePolicy.IsRetryable(nre));
        Assert.False(StorageReadFailure.IsReadFailure(nre));
    }

    [Fact]
    public void Describe_Transient_DoesNotPromiseInstantRecovery()
    {
        var text = StorageFailureClassifier.Describe(new TimeoutException("slow"));

        Assert.Contains("重试", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_Deterministic_SaysManualActionRequired()
    {
        var text = StorageFailureClassifier.Describe(new UnauthorizedAccessException("denied"));

        Assert.Contains("人工处理", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_Defect_AdmitsItIsNotStorage()
    {
        var text = StorageFailureClassifier.Describe(new InvalidOperationException("bad state"));

        Assert.Contains("代码缺陷", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// <see cref="DbException"/> 是抽象类，测试里需要一个具体实现来代表驱动异常.
    /// </summary>
    private sealed class FakeDbException : DbException
    {
        public FakeDbException(string message)
            : base(message)
        {
        }
    }
}
