// <copyright file="StorageStartupState.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services;

/// <summary>
/// 存储初始化的阶段.
/// </summary>
public enum StorageStartupPhase
{
    /// <summary>
    /// 尚未开始（宿主刚起来，后台初始化还没跑到）.
    /// </summary>
    Pending,

    /// <summary>
    /// 正在初始化（建库建表、补列）.
    /// </summary>
    Initializing,

    /// <summary>
    /// 已就绪.
    /// </summary>
    Ready,

    /// <summary>
    /// 初始化失败，且未重试成功.
    /// </summary>
    Failed,
}

/// <summary>
/// 存储初始化状态的只读快照.
/// </summary>
/// <remarks>
/// 用普通类而不是 record：本项目的 StyleCop 版本对 record 会抛 SA1201 分析器异常（AD0001）。
/// </remarks>
public sealed class StorageStartupSnapshot
{
    /// <summary>
    /// Initializes a new instance of the <see cref="StorageStartupSnapshot"/> class.
    /// </summary>
    /// <param name="phase">阶段.</param>
    /// <param name="storageName">存储实现名.</param>
    /// <param name="elapsedSeconds">已耗时（秒）；未开始时为 0.</param>
    /// <param name="error">失败原因；非失败态为 null.</param>
    public StorageStartupSnapshot(StorageStartupPhase phase, string? storageName, double elapsedSeconds, string? error)
    {
        this.Phase = phase;
        this.StorageName = storageName;
        this.ElapsedSeconds = elapsedSeconds;
        this.Error = error;
    }

    /// <summary>
    /// Gets 阶段.
    /// </summary>
    public StorageStartupPhase Phase { get; }

    /// <summary>
    /// Gets 存储实现名.
    /// </summary>
    public string? StorageName { get; }

    /// <summary>
    /// Gets 已耗时（秒）；未开始时为 0.
    /// </summary>
    public double ElapsedSeconds { get; }

    /// <summary>
    /// Gets 失败原因；非失败态为 null.
    /// </summary>
    public string? Error { get; }

    /// <summary>
    /// Gets a value indicating whether 是否已经可以对外服务（只有 <see cref="StorageStartupPhase.Ready"/> 为 true）.
    /// </summary>
    public bool Ready => this.Phase == StorageStartupPhase.Ready;

    /// <summary>
    /// Gets a value indicating whether 是否仍可能就绪（<see cref="StorageStartupPhase.Pending"/> 或 <see cref="StorageStartupPhase.Initializing"/>）.
    /// </summary>
    public bool Starting => this.Phase == StorageStartupPhase.Pending || this.Phase == StorageStartupPhase.Initializing;

    /// <summary>
    /// Gets 对外呈现的状态字面量：starting / ready / unhealthy.
    /// </summary>
    public string Status => this.Phase switch
    {
        StorageStartupPhase.Ready => "ready",
        StorageStartupPhase.Failed => "unhealthy",
        _ => "starting",
    };
}

/// <summary>
/// 记录"存储初始化进行到哪一步"的进程内状态，供 /health 与 /ready 读取.
/// </summary>
/// <remarks>
/// <para>
/// 存在的理由：MySQL 首次建表要走一遍 CREATE TABLE + 补列，冷启动实测 1~2 分钟。
/// 修前这段是在 <c>app.RunAsync()</c> 之前 <c>await</c> 的，Kestrel 根本没监听，
/// 探活只能拿到"目标计算机积极拒绝"，编排层据此判死并重启——而进程本身完全正常。
/// </para>
/// <para>
/// 现在初始化挪到后台，HTTP 立刻监听；探活去看这里的状态，就能区分
/// "还在初始化（该等）"与"初始化失败（该看日志）"，而不是一律当成不可用。
/// </para>
/// </remarks>
public sealed class StorageStartupState
{
    private readonly object gate = new object();

    private StorageStartupPhase phase = StorageStartupPhase.Pending;
    private string? storageName;
    private string? error;
    private DateTime startedUtc = DateTime.UtcNow;
    private DateTime? finishedUtc;

    /// <summary>
    /// 标记开始初始化.
    /// </summary>
    /// <param name="name">存储实现名.</param>
    public void MarkStarted(string? name)
    {
        lock (this.gate)
        {
            this.storageName = name ?? this.storageName;

            // 重复调用不重置计时器：那会让"卡了 90 秒"看起来像"刚开始"
            if (this.phase == StorageStartupPhase.Pending)
            {
                this.startedUtc = DateTime.UtcNow;
            }

            if (this.phase != StorageStartupPhase.Failed)
            {
                this.phase = StorageStartupPhase.Initializing;
            }
        }
    }

    /// <summary>
    /// 标记初始化成功.
    /// </summary>
    public void MarkReady()
    {
        lock (this.gate)
        {
            // 失败是终态：迟到的成功不能把"已经报过错"抹成健康，
            // 否则运维会看到一条报错日志 + 一个健康端点，不知道信哪个
            if (this.phase == StorageStartupPhase.Failed)
            {
                return;
            }

            this.phase = StorageStartupPhase.Ready;
            this.error = null;
            this.finishedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 标记初始化失败.
    /// </summary>
    /// <param name="exception">异常.</param>
    public void MarkFailed(Exception exception)
    {
        lock (this.gate)
        {
            this.phase = StorageStartupPhase.Failed;
            this.error = exception?.Message ?? "unknown";
            this.finishedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// 取当前状态快照.
    /// </summary>
    /// <returns>快照.</returns>
    public StorageStartupSnapshot Snapshot()
    {
        lock (this.gate)
        {
            var end = this.finishedUtc ?? DateTime.UtcNow;
            var elapsed = Math.Max(0, (end - this.startedUtc).TotalSeconds);
            return new StorageStartupSnapshot(this.phase, this.storageName, Math.Round(elapsed, 3), this.error);
        }
    }
}
