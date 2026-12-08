// <copyright file="ContentDuplicateTrackerTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Dedup;

using CrawlerFramework.CrawlerCore.Dedup;
using Xunit;

/// <summary>
/// 单轮内容去重登记表：同指纹只认第一份，同 URL 不算重复，空指纹不参与.
/// </summary>
public sealed class ContentDuplicateTrackerTests
{
    /// <summary>
    /// 同指纹的第二个 URL 判为重复，并给出首个 URL.
    /// </summary>
    [Fact]
    public void TryRegister_SecondUrlWithSameFingerprint_IsDuplicate()
    {
        var tracker = new ContentDuplicateTracker();

        Assert.False(tracker.TryRegister("abc123", "https://a.test/one", out _));

        var isDuplicate = tracker.TryRegister("abc123", "https://a.test/two", out var original);

        Assert.True(isDuplicate);
        Assert.Equal("https://a.test/one", original);
        Assert.Equal(1, tracker.DuplicateCount);
        Assert.Equal(1, tracker.FingerprintCount);
    }

    /// <summary>
    /// 同一个 URL 再次抓到同样内容是更新，不是重复；否则重抓的页会被自己清空.
    /// </summary>
    [Fact]
    public void TryRegister_SameUrlTwice_IsNotDuplicate()
    {
        var tracker = new ContentDuplicateTracker();

        tracker.TryRegister("abc123", "https://a.test/one", out _);
        var isDuplicate = tracker.TryRegister("abc123", "https://a.test/one", out _);

        Assert.False(isDuplicate);
        Assert.Equal(0, tracker.DuplicateCount);
    }

    /// <summary>
    /// 没有指纹（空/空白）的页面不参与去重：算不出内容是否相同，就不能判重复.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryRegister_WithoutFingerprint_IsNeverDuplicate(string? fingerprint)
    {
        var tracker = new ContentDuplicateTracker();

        Assert.False(tracker.TryRegister(fingerprint, "https://a.test/one", out _));
        Assert.False(tracker.TryRegister(fingerprint, "https://a.test/two", out _));
        Assert.Equal(0, tracker.DuplicateCount);
    }

    /// <summary>
    /// Reset 之后上一轮的指纹不能带到下一轮，否则第二次运行会整站被判成重复.
    /// </summary>
    [Fact]
    public void Reset_ForgetsPreviousRun()
    {
        var tracker = new ContentDuplicateTracker();
        tracker.TryRegister("abc123", "https://a.test/one", out _);
        tracker.TryRegister("abc123", "https://a.test/two", out _);

        tracker.Reset();

        Assert.Equal(0, tracker.FingerprintCount);
        Assert.Equal(0, tracker.DuplicateCount);
        Assert.False(tracker.TryRegister("abc123", "https://a.test/three", out _));
    }
}