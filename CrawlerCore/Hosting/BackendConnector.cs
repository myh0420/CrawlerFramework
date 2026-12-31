// <copyright file="BackendConnector.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Hosting;

/// <summary>
/// 对一个"已拉起的后端进程"的最小视角：编排只需要知道它还在不在、退出码是什么。
/// </summary>
/// <remarks>
/// 抽这一层是为了让编排逻辑能在测试里被驱动：测试不需要真的起进程，
/// 只要给一个"已退出、退出码 3"的假句柄，就能走到那条报错分支。
/// </remarks>
public interface IBackendProcessHandle
{
    /// <summary>Gets a value indicating whether 进程是否已退出。</summary>
    bool HasExited { get; }

    /// <summary>Gets 退出码（<see cref="HasExited"/> 为 true 时有效）。</summary>
    int ExitCode { get; }
}

/// <summary>
/// 编排的结论：最后用哪个端口、后端是不是本壳拉起来的、给状态栏的那句话。
/// </summary>
/// <param name="Port">最终使用的端口。</param>
/// <param name="StartedByShell">true 表示本壳拉起的（关壳时会带走），false 表示复用已有实例。</param>
/// <param name="Message">面向用户的一句话。</param>
public sealed record BackendConnectionResult(int Port, bool StartedByShell, string Message);

/// <summary>
/// 桌面壳"保证有一个可用后端"的编排规则：先复用、再判断占用、最后拉起并等就绪。
///
/// <para>
/// 这段逻辑原来长在 <c>CrawlerDesktop</c> 的 <c>BackendLauncher</c> 里，而壳是
/// <c>net9.0-windows</c> 的界面程序集，测试项目引用不了 —— 于是"候选循环 / 端口被占 /
/// 超时 / 进程提前退出"四条分支只能靠真机撞。搬到这里并把这五件事（端口预检、健康判定、
/// 拉起后端、时钟、轮询延迟）都做成注入点后，四条分支都能在毫秒级被驱动到。
/// </para>
/// </summary>
public sealed class BackendConnector
{
    private readonly Func<int, CancellationToken, Task<bool>> _isPortListening;
    private readonly Func<int, CancellationToken, Task<bool>> _isBackendHealthy;
    private readonly Func<int, CancellationToken, Task<IBackendProcessHandle>> _startBackend;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan _healthTimeout;
    private readonly TimeSpan _pollInterval;

    /// <summary>
    /// 初始化一个编排器。
    /// </summary>
    /// <param name="candidatePorts">按顺序尝试复用的端口（通常含偏好端口）。</param>
    /// <param name="preferredPort">本壳自己拉起后端时用的端口。</param>
    /// <param name="isPortListening">端口预检（TCP，不判断是谁）。</param>
    /// <param name="isBackendHealthy">健康判定（只认本产品后端且已就绪）。</param>
    /// <param name="startBackend">拉起后端，返回它的句柄；找不到可执行文件时由它自己抛。</param>
    /// <param name="healthTimeout">拉起后等就绪的总时长。</param>
    /// <param name="pollInterval">两次健康检查之间的间隔。</param>
    /// <param name="utcNow">当前时间（测试里可换成可推进的假时钟）。</param>
    /// <param name="delay">等待（测试里可换成空操作）。</param>
    public BackendConnector(
        IReadOnlyList<int> candidatePorts,
        int preferredPort,
        Func<int, CancellationToken, Task<bool>> isPortListening,
        Func<int, CancellationToken, Task<bool>> isBackendHealthy,
        Func<int, CancellationToken, Task<IBackendProcessHandle>> startBackend,
        TimeSpan healthTimeout,
        TimeSpan pollInterval,
        Func<DateTimeOffset> utcNow,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        ArgumentNullException.ThrowIfNull(candidatePorts);
        ArgumentNullException.ThrowIfNull(isPortListening);
        ArgumentNullException.ThrowIfNull(isBackendHealthy);
        ArgumentNullException.ThrowIfNull(startBackend);
        ArgumentNullException.ThrowIfNull(utcNow);
        ArgumentNullException.ThrowIfNull(delay);

        this.CandidatePorts = candidatePorts;
        this.PreferredPort = preferredPort;
        this._isPortListening = isPortListening;
        this._isBackendHealthy = isBackendHealthy;
        this._startBackend = startBackend;
        this._healthTimeout = healthTimeout;
        this._pollInterval = pollInterval;
        this._utcNow = utcNow;
        this._delay = delay;
    }

    /// <summary>Gets 按顺序尝试复用的端口。</summary>
    public IReadOnlyList<int> CandidatePorts { get; }

    /// <summary>Gets 本壳自己拉起后端时用的端口。</summary>
    public int PreferredPort { get; }

    /// <summary>
    /// 保证有一个可用后端：已在跑就复用，没在跑就拉起并等就绪。
    /// </summary>
    /// <param name="progress">进度文案回调（可为 null）。</param>
    /// <param name="hint">拼在失败文案末尾的补充信息（壳用来附上日志目录）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>编排结论。</returns>
    /// <exception cref="InvalidOperationException">偏好端口被别人占着，或后端拉起后立刻退出。</exception>
    /// <exception cref="TimeoutException">超过 <c>healthTimeout</c> 仍未就绪。</exception>
    public async Task<BackendConnectionResult> EnsureAsync(
        IProgress<string>? progress,
        string? hint,
        CancellationToken cancellationToken)
    {
        var suffix = string.IsNullOrWhiteSpace(hint) ? string.Empty : " " + hint;

        // ① 先看有没有已经在跑的本产品后端：谁健康就复用谁。
        // 预检为 false 时直接跳过、不发 HTTP —— 端口没人听（或在静默丢包）时发 HTTP 只能白等超时。
        foreach (var candidate in this.CandidatePorts)
        {
            if (!await this._isPortListening(candidate, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (await this._isBackendHealthy(candidate, cancellationToken).ConfigureAwait(false))
            {
                return new BackendConnectionResult(
                    candidate,
                    false,
                    $"已连接到运行中的后端（端口 {candidate}）");
            }
        }

        // ② 偏好端口被别人的程序占着：不要硬启，硬启只会得到一句 "address already in use"
        if (await this._isPortListening(this.PreferredPort, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"端口 {this.PreferredPort} 已被占用，但响应的不是 CrawlerFramework 后端。" + Environment.NewLine
                + "请先关掉占用该端口的程序，再重开桌面窗口。");
        }

        // ③ 拉起
        progress?.Report($"正在启动本地服务（端口 {this.PreferredPort}）…");
        var process = await this._startBackend(this.PreferredPort, cancellationToken).ConfigureAwait(false);

        // ④ 等就绪
        var deadline = this._utcNow() + this._healthTimeout;
        while (this._utcNow() < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await this._isBackendHealthy(this.PreferredPort, cancellationToken).ConfigureAwait(false))
            {
                return new BackendConnectionResult(
                    this.PreferredPort,
                    true,
                    $"本地服务已就绪（端口 {this.PreferredPort}）");
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"后端启动后退出，退出码 {process.ExitCode}。{suffix}".TrimEnd());
            }

            await this._delay(this._pollInterval, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"{this._healthTimeout.TotalSeconds:0} 秒内端口 {this.PreferredPort} 上的后端没有就绪。{suffix}".TrimEnd());
    }
}
