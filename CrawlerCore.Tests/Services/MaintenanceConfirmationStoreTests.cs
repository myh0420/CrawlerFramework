// <copyright file="MaintenanceConfirmationStoreTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// 破坏性运维动作二次确认令牌的测试.
/// </summary>
public class MaintenanceConfirmationStoreTests
{
    private const string Scope = "maintenance:cleanup:blobs";

    /// <summary>
    /// 签发后带同一范围可消费一次.
    /// </summary>
    [Fact]
    public void TryConsume_SameScope_SucceedsOnce()
    {
        var store = new MaintenanceConfirmationStore();

        var token = store.Issue(Scope);

        Assert.True(store.TryConsume(token, Scope, out var error));
        Assert.Null(error);
    }

    /// <summary>
    /// 令牌只能使用一次：重放必须被拒.
    /// </summary>
    [Fact]
    public void TryConsume_Replay_IsRejected()
    {
        var store = new MaintenanceConfirmationStore();
        var token = store.Issue(Scope);

        Assert.True(store.TryConsume(token, Scope, out _));

        Assert.False(store.TryConsume(token, Scope, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>
    /// 令牌按 target 绑定：换成别的范围必须被拒，且该令牌随即作废.
    /// </summary>
    [Fact]
    public void TryConsume_ScopeMismatch_IsRejectedAndBurnsToken()
    {
        var store = new MaintenanceConfirmationStore();
        var token = store.Issue(Scope);

        Assert.False(store.TryConsume(token, "maintenance:cleanup:all", out var error));
        Assert.Contains("不匹配", error);

        // 范围不符已经把令牌取走，换回正确范围也不能再用
        Assert.False(store.TryConsume(token, Scope, out _));
    }

    /// <summary>
    /// 超过有效期后不可用.
    /// </summary>
    [Fact]
    public void TryConsume_Expired_IsRejected()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new MaintenanceConfirmationStore(() => now, TimeSpan.FromSeconds(30));
        var token = store.Issue(Scope);

        now = now.AddSeconds(31);

        Assert.False(store.TryConsume(token, Scope, out var error));
        Assert.Contains("过期", error);
    }

    /// <summary>
    /// 未知令牌与空令牌都不可用，且给出可执行的提示.
    /// </summary>
    /// <param name="token">待校验令牌.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-real-token")]
    public void TryConsume_UnknownOrEmpty_IsRejected(string? token)
    {
        var store = new MaintenanceConfirmationStore();

        Assert.False(store.TryConsume(token, Scope, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>
    /// 签发量超过上限时不会无限增长：最旧的那枚先被丢掉.
    /// </summary>
    [Fact]
    public void Issue_OverCapacity_DropsEarliestToken()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new MaintenanceConfirmationStore(() => now);

        var first = store.Issue(Scope);
        for (var i = 0; i < 40; i++)
        {
            // 每次签发都把时钟往前推一点，令牌的到期时间才有先后
            now = now.AddMilliseconds(10);
            store.Issue(Scope);
        }

        Assert.False(store.TryConsume(first, Scope, out _));
    }

    /// <summary>
    /// 过期令牌会在下一次签发时被清掉，不占用名额.
    /// </summary>
    [Fact]
    public void Issue_PurgesExpiredEntries()
    {
        var now = DateTimeOffset.UtcNow;
        var store = new MaintenanceConfirmationStore(() => now, TimeSpan.FromSeconds(10));
        var stale = store.Issue(Scope);

        now = now.AddSeconds(11);
        var fresh = store.Issue(Scope);

        Assert.False(store.TryConsume(stale, Scope, out _));
        Assert.True(store.TryConsume(fresh, Scope, out _));
    }
}