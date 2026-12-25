// <copyright file="StorageReadinessGate.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services;

/// <summary>
/// "这次读请求能不能立刻答"的判定结果.
/// </summary>
/// <remarks>
/// 用普通类而不是 record：本项目的 StyleCop 版本对 record 会抛 SA1201 分析器异常（AD0001）。
/// </remarks>
public sealed class StorageGateDecision
{
    /// <summary>
    /// Initializes a new instance of the <see cref="StorageGateDecision"/> class.
    /// </summary>
    /// <param name="allow">是否放行.</param>
    /// <param name="retryAfterSeconds">建议重试间隔（秒）；放行时为 0.</param>
    /// <param name="state">阶段名，与 <c>/status</c> 的 <c>storageState</c> 同一套字面量（Ready / Initializing / Failed …）.</param>
    /// <param name="initSeconds">初始化已耗时（秒）；状态未知时为 null.</param>
    /// <param name="message">给调用方的说明；放行时为 null.</param>
    public StorageGateDecision(bool allow, int retryAfterSeconds, string state, double? initSeconds, string? message)
    {
        this.Allow = allow;
        this.RetryAfterSeconds = retryAfterSeconds;
        this.State = state;
        this.InitSeconds = initSeconds;
        this.Message = message;
    }

    /// <summary>
    /// Gets a value indicating whether 是否放行（存储已就绪，或根本没有初始化状态可看）.
    /// </summary>
    public bool Allow { get; }

    /// <summary>
    /// Gets 建议重试间隔（秒）.
    /// </summary>
    public int RetryAfterSeconds { get; }

    /// <summary>
    /// Gets 阶段名，与 <c>/status</c> 的 <c>storageState</c> 同一套字面量.
    /// </summary>
    /// <remarks>
    /// 刻意不用 <c>/health</c> 的 starting/unhealthy：同一个响应体里叫 <c>storageState</c> 的字段，
    /// 必须和 <c>/status</c> 给的值对得上，否则调用方得维护两套映射才知道"现在到底什么状态"。
    /// </remarks>
    public string State { get; }

    /// <summary>
    /// Gets 初始化已耗时（秒）.
    /// </summary>
    public double? InitSeconds { get; }

    /// <summary>
    /// Gets 给调用方的说明.
    /// </summary>
    public string? Message { get; }
}

/// <summary>
/// 读端点在"存储未就绪"窗口里的统一判定.
/// </summary>
/// <remarks>
/// <para>
/// 上一轮只让 <c>/status</c> 快答，其余读端点（如 <c>/statistics</c>）仍会去拿初始化持有的锁，
/// MySQL 冷启动实测要等 13.78s 才返回。对定时轮询的面板来说，这跟挂掉没区别——
/// 但它其实有明确答案："现在不能答，5 秒后再来"。
/// </para>
/// <para>
/// 所以这里把"能不能答"的判断从控制器里拎出来：纯函数、无 IO、可单测。
/// 放行的条件只有两种——没有注册初始化状态（Console/单测场景，保持旧行为），或状态就是 Ready。
/// </para>
/// </remarks>
public static class StorageReadinessGate
{
    /// <summary>
    /// 初始化尚未完成时的建议重试间隔（秒）.
    /// </summary>
    /// <remarks>
    /// 数值定义在第 86 项建的 <c>StorageRetryAfter</c> 里，这里只做转发 —— 三个档位原先各写一处，
    /// 改一个忘一个的代价是同一件事在不同端点给出不同数字。
    /// </remarks>
    public const int StartingRetryAfterSeconds = Diagnostics.StorageRetryAfter.InitializingSeconds;

    /// <summary>
    /// 初始化已失败（终态）时的建议重试间隔（秒）：秒级重试没有意义，给一个足够长的值，
    /// 让调用方停下来看日志，而不是朝一个永远不会就绪的端点连刷.
    /// </summary>
    public const int UnhealthyRetryAfterSeconds = Diagnostics.StorageRetryAfter.InitializationFailedSeconds;

    /// <summary>
    /// 判断读请求能否立刻答.
    /// </summary>
    /// <param name="state">存储初始化状态；为 null 表示未注册，视为已就绪.</param>
    /// <returns>判定结果.</returns>
    public static StorageGateDecision Evaluate(StorageStartupState? state)
    {
        if (state == null)
        {
            return new StorageGateDecision(true, 0, "NotTracked", null, null);
        }

        var snapshot = state.Snapshot();
        if (snapshot.Ready)
        {
            return new StorageGateDecision(true, 0, snapshot.Phase.ToString(), snapshot.ElapsedSeconds, null);
        }

        if (snapshot.Phase == StorageStartupPhase.Failed)
        {
            var reason = string.IsNullOrWhiteSpace(snapshot.Error) ? "未知原因" : snapshot.Error.Trim().TrimEnd('.', '。', ';', '；');
            var failedMessage = $"存储初始化失败：{reason}。这是终态，重启进程前重试不会恢复；详见 /health 的 storageError。";
            return new StorageGateDecision(false, UnhealthyRetryAfterSeconds, snapshot.Phase.ToString(), snapshot.ElapsedSeconds, failedMessage);
        }

        var elapsed = snapshot.ElapsedSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        var startingMessage = snapshot.Phase == StorageStartupPhase.Pending
            ? $"存储初始化尚未开始（宿主刚启动）。请 {StartingRetryAfterSeconds} 秒后重试，或用 /ready 看进度。"
            : $"存储初始化中（已 {elapsed}s），本次请求不去排队等锁。请 {StartingRetryAfterSeconds} 秒后重试，或用 /ready 看进度。";
        return new StorageGateDecision(false, StartingRetryAfterSeconds, snapshot.Phase.ToString(), snapshot.ElapsedSeconds, startingMessage);
    }
}
