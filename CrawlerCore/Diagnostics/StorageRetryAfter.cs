// <copyright file="StorageRetryAfter.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Diagnostics;

/// <summary>
/// 存储不可用时给出的 <c>Retry-After</c> 秒数，三档集中在这一处.
/// </summary>
/// <remarks>
/// <para>
/// 为什么要集中：这三个数字原来散在三个类里 —— <c>StorageReadinessGate</c> 的 5（初始化中）
/// 与 60（初始化失败）、<c>StorageReadFailure</c> 的 5（运行时读失败）。其中两个都是 5，
/// 各自定义一份。改一个忘另一个，就会出现「同一种等 5 秒再来，两个端点给出不同数字」，
/// 而调用方只会按最坏的那个值重试。
/// </para>
/// <para>
/// 为什么<b>不</b>把三档并成同一个数：它们的含义本来就不同。
/// 初始化完成会自己走到头，等 5 秒有意义；初始化失败是终态，重启进程前不会恢复，
/// 这时候答"5 秒后再来"等于让面板朝一个永远不会好的端点连刷。
/// 所以这里集中的是<b>定义点</b>，不是数值 —— 数值仍分档，且下面用不变量测试锁住相对关系。
/// </para>
/// <para>
/// 运行时读失败分两种：瞬时（后端超时/连接中断）给 5 秒；确定性（权限/路径/容量）不给
/// <c>Retry-After</c> 头 —— 见 <see cref="ReadDeterministicSeconds"/>。
/// </para>
/// </remarks>
public static class StorageRetryAfter
{
    /// <summary>
    /// 初始化尚未完成：等下去确实会好，给一个短间隔让面板继续轮询.
    /// </summary>
    public const int InitializingSeconds = 5;

    /// <summary>
    /// 初始化已失败（终态）：秒级重试没有意义，给一个足够长的值让调用方停下来看日志.
    /// </summary>
    /// <remarks>
    /// 必须明显长于 <see cref="InitializingSeconds"/>。这两个值一旦被改成一样，
    /// 「终态」与「进行中」在调用方看来就没有区别了 —— 面板会按短间隔持续撞一个死掉的端点。
    /// </remarks>
    public const int InitializationFailedSeconds = 60;

    /// <summary>
    /// 运行时读失败且属瞬时故障：与"初始化中"同档，因为对调用方是同一件事 —— 过一会儿再来.
    /// </summary>
    public const int ReadTransientSeconds = 5;

    /// <summary>
    /// 运行时读失败且属确定性故障（权限/路径/容量）：<b>不</b>提"多久之后再来"。
    /// </summary>
    /// <remarks>
    /// 用 null 而不是 0：0 秒会被某些客户端理解成"立刻重试"，反而更糟。
    /// </remarks>
    public static int? ReadDeterministicSeconds => null;
}
