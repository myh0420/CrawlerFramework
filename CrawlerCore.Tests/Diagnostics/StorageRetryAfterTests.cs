// <copyright file="StorageRetryAfterTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Diagnostics;

using CrawlerFramework.CrawlerCore.Diagnostics;
using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// 第 86 项：<c>Retry-After</c> 三档集中后，相对关系不许被改坏.
/// </summary>
/// <remarks>
/// <para>
/// 这批用例测的不是"数字等于几"（那只会在调参时误报），而是<b>相对关系</b>：
/// 终态必须比进行中长得多，瞬时故障必须给一个正数，确定性故障必须不给。
/// </para>
/// <para>
/// 为什么要锁：这三个数字以前各写一处，两个都是 5。若哪天有人为了"统一"把 60 也改成 5，
/// 面板就会每 5 秒撞一个永不恢复的端点 —— 代码照常编译、日志照常打、没有一处会报错。
/// </para>
/// </remarks>
public class StorageRetryAfterTests
{
    /// <summary>
    /// 终态的重试间隔必须明显长于进行中 —— 至少 2 倍，防"改成一样"这种静默事故.
    /// </summary>
    /// <remarks>
    /// 取 2 倍而不是"严格大于"：5 秒与 6 秒在体感上是同一档，都达不到"让调用方停下来看日志"的目的。
    /// </remarks>
    [Fact]
    public void InitializationFailed_IsFarLongerThanInitializing()
    {
        Assert.True(
            StorageRetryAfter.InitializationFailedSeconds >= StorageRetryAfter.InitializingSeconds * 2,
            $"终态 Retry-After（{StorageRetryAfter.InitializationFailedSeconds}s）不足以让调用方停下来，" +
            $"与进行中（{StorageRetryAfter.InitializingSeconds}s）拉不开差距");
    }

    /// <summary>
    /// 所有"给数字"的档位都必须是正数：0 会被客户端理解成"立刻重试".
    /// </summary>
    [Fact]
    public void AllPositiveTiers_ArePositive()
    {
        Assert.True(StorageRetryAfter.InitializingSeconds > 0);
        Assert.True(StorageRetryAfter.InitializationFailedSeconds > 0);
        Assert.True(StorageRetryAfter.ReadTransientSeconds > 0);
    }

    /// <summary>
    /// 确定性读故障不给 Retry-After：给一个数字就是承诺它会自己好.
    /// </summary>
    [Fact]
    public void ReadDeterministic_GivesNoRetryAfter()
    {
        Assert.Null(StorageRetryAfter.ReadDeterministicSeconds);
    }

    /// <summary>
    /// 门控与读失败两处引用的就是这几个常量 —— 两处不再各存一份拷贝.
    /// </summary>
    /// <remarks>
    /// 这几条是"并表"本身的可验证部分：只要有人把某个类里的常量改回字面量，
    /// 值一旦分叉，这里立刻红。
    /// </remarks>
    [Fact]
    public void GateAndReadFailure_ShareTheSameDefinitions()
    {
        Assert.Equal(StorageRetryAfter.InitializingSeconds, StorageReadinessGate.StartingRetryAfterSeconds);
        Assert.Equal(StorageRetryAfter.InitializationFailedSeconds, StorageReadinessGate.UnhealthyRetryAfterSeconds);
        Assert.Equal(StorageRetryAfter.ReadTransientSeconds, StorageReadFailure.RetryAfterSeconds);
        Assert.Equal(StorageRetryAfter.ReadTransientSeconds, StorageUnavailablePayload.ReadFailureRetryAfterSeconds);
    }

    /// <summary>
    /// "初始化中"与"运行时瞬时读失败"是同一档：对调用方都是"过一会儿再来".
    /// </summary>
    /// <remarks>
    /// 若哪天把这两档拉开（比如 5 与 15），调用方就得为同一件事维护两张等待表，
    /// 而它并没有任何依据判断该等哪一档 —— 两处的 <c>storageState</c> 不同，但该做什么是一样的。
    /// </remarks>
    [Fact]
    public void InitializingAndTransientRead_AreSameTier()
    {
        Assert.Equal(StorageRetryAfter.InitializingSeconds, StorageRetryAfter.ReadTransientSeconds);
    }
}
