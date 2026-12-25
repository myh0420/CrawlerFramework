namespace CrawlerFramework.CrawlerCore.Tests.Diagnostics;

using CrawlerFramework.CrawlerCore.Diagnostics;
using Xunit;

/// <summary>
/// 503 正文：两种情形共用一套字段，只有 <c>storageState</c> / <c>storageInitSeconds</c> / <c>hint</c> 不同.
/// </summary>
public class StorageUnavailablePayloadTests
{
    [Fact]
    public void ForReadFailure_UsesUnreadableStateAndFixedNote()
    {
        var payload = StorageUnavailablePayload.ForReadFailure("trace-1");

        Assert.Equal(StorageUnavailablePayload.UnreadableState, payload.StorageState);
        Assert.Equal("Unreadable", payload.StorageState);
        Assert.Equal(StorageReadFailure.Note, payload.Error);
        Assert.True(payload.StorageReady);
        Assert.False(payload.StorageAvailable);
        Assert.Null(payload.StorageInitSeconds);
        Assert.Equal(StorageUnavailablePayload.ReadFailureRetryAfterSeconds, payload.RetryAfterSeconds);
        Assert.Equal("trace-1", payload.TraceId);
    }

    [Fact]
    public void ForReadFailure_WithEmptyTraceId_KeepsFieldButEmpty()
    {
        // 取不到 traceId 时字段仍在（面板按固定字段读），只是值为空 —— 而不是少一个键
        Assert.Equal(string.Empty, StorageUnavailablePayload.ForReadFailure(null).TraceId);
        Assert.Equal(string.Empty, StorageUnavailablePayload.ForReadFailure("   ").TraceId);
    }

    [Fact]
    public void ForInitializing_KeepsGateMessageAndState()
    {
        var payload = StorageUnavailablePayload.ForInitializing("Initializing", 3.5, 5, "存储还在初始化", "trace-2");

        Assert.Equal("Initializing", payload.StorageState);
        Assert.Equal("存储还在初始化", payload.Error);
        Assert.Equal(3.5, payload.StorageInitSeconds);
        Assert.False(payload.StorageReady);
        Assert.False(payload.StorageAvailable);
        Assert.Equal(5, payload.RetryAfterSeconds);
        Assert.Equal("trace-2", payload.TraceId);
    }

    [Fact]
    public void BothFactories_KeepLevelLog()
    {
        // 503 不区分 user/log 使用方判断，但字段要恒定存在：两边都是 log
        Assert.Equal("log", StorageUnavailablePayload.ForReadFailure("t").Level);
        Assert.Equal("log", StorageUnavailablePayload.ForInitializing("Failed", null, 5, "m", "t").Level);
    }

    [Fact]
    public void RetryAfterSeconds_MatchesStorageReadFailureConstant()
    {
        // 响应头 Retry-After 与正文 retryAfterSeconds 同源，防两处各写一个数字
        Assert.Equal(StorageReadFailure.RetryAfterSeconds, StorageUnavailablePayload.ReadFailureRetryAfterSeconds);
    }
}
