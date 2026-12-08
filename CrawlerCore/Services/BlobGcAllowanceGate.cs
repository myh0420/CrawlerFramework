// <copyright file="BlobGcAllowanceGate.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services;

using System.Globalization;
using CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 内容块回收的“空引用集放行”判定结果.
/// </summary>
/// <remarks>
/// 用普通类而不是 record：本项目的 StyleCop 版本对 record 会抛 SA1201 分析器异常（AD0001，
/// 现存 `MaintenanceConfirmationStore.Entry` 已在触发），一个只读三字段的结果类型不必再叠加同样的问题。
/// </remarks>
public sealed class BlobGcAllowanceState
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BlobGcAllowanceState"/> class.
    /// </summary>
    /// <param name="permitted">是否允许在“读到 0 条引用”时执行删除.</param>
    /// <param name="reason">判定原因，取值见 <see cref="BlobGcAllowanceGate"/> 的 Reason 常量.</param>
    /// <param name="until">生效截止时间（UTC）；未配置或解析失败时为 null.</param>
    public BlobGcAllowanceState(bool permitted, string reason, DateTimeOffset? until)
    {
        this.Permitted = permitted;
        this.Reason = reason;
        this.Until = until;
    }

    /// <summary>
    /// Gets a value indicating whether 是否允许在“读到 0 条引用”时执行删除.
    /// </summary>
    public bool Permitted { get; }

    /// <summary>
    /// Gets 判定原因，取值见 <see cref="BlobGcAllowanceGate"/> 的 Reason 常量.
    /// </summary>
    public string Reason { get; }

    /// <summary>
    /// Gets 生效截止时间（UTC）；未配置或解析失败时为 null.
    /// </summary>
    public DateTimeOffset? Until { get; }

    /// <summary>
    /// Gets a value indicating whether 配置里表达了“想放行”的意图（开关或时间戳任一存在）.
    /// </summary>
    /// <remarks>
    /// 用来区分“压根没想放行”（不说话）和“想放行但条件不成立”（要报警），前者不该刷警告日志。
    /// </remarks>
    public bool HasIntent => this.Reason != BlobGcAllowanceGate.ReasonNone;

    /// <summary>
    /// 复制一份并标记为“已用过”.
    /// </summary>
    /// <returns>不放行、原因为 already-used 的结果.</returns>
    public BlobGcAllowanceState ToAlreadyUsed()
    {
        return new BlobGcAllowanceState(false, BlobGcAllowanceGate.ReasonAlreadyUsed, this.Until);
    }
}

/// <summary>
/// 把配置里的“空引用集放行”从永久布尔改判为限时窗口，并保证一个窗口只被用一次.
/// </summary>
/// <remarks>
/// <para>要解决的具体问题：<c>allowEmptyReferenceSet=true</c> 写在配置文件里就是永久的，
/// 而它的后果是“引用集读空时也照删所有 blob”——一次误配（连错库、换错后端）之后每一轮都在自毁，没人再看得见。</para>
/// <para>三条规则：</para>
/// <list type="number">
/// <item>必须同时有开关（<c>allowEmptyReferenceSet=true</c>）和时间点（<c>allowUntil</c>），缺一个都不放行。
/// 开关表达“我知道后果”，时间点表达“只在这段时间内”。</item>
/// <item>到点即失效，不看“有没有被用到”，也不自动续期。时间戳解析失败按不放行处理（fail closed）。</item>
/// <item>同一进程内同一个 <c>allowUntil</c> 只放行一次：用过之后再评估返回 <c>already-used</c>。
/// 进程重启会重置这条（配置读的是磁盘上的同一个值），所以时间窗才是真正的兜底。</item>
/// </list>
/// </remarks>
public sealed class BlobGcAllowanceGate
{
    /// <summary>没有配置任何放行意图.</summary>
    public const string ReasonNone = "none";

    /// <summary>配了时间戳但开关没开.</summary>
    public const string ReasonSwitchOff = "switch-off";

    /// <summary>开关开了但没给时间戳（旧配置的写法）.</summary>
    public const string ReasonUntilMissing = "until-missing";

    /// <summary>时间戳不是合法的 ISO 8601.</summary>
    public const string ReasonUntilInvalid = "until-invalid";

    /// <summary>时间窗内，放行.</summary>
    public const string ReasonWindowActive = "window-active";

    /// <summary>时间窗已过.</summary>
    public const string ReasonWindowExpired = "window-expired";

    /// <summary>同一个窗口在本进程内已经用过一次.</summary>
    public const string ReasonAlreadyUsed = "already-used";

    private DateTimeOffset? consumedUntil;

    /// <summary>
    /// 只按配置判定，不带“已用过”状态；端点回显当前配置是否处于放行窗口时用这个.
    /// </summary>
    /// <param name="config">回收配置.</param>
    /// <param name="now">当前时间.</param>
    /// <returns>判定结果.</returns>
    public static BlobGcAllowanceState EvaluateConfig(BlobGcConfig? config, DateTimeOffset now)
    {
        if (config == null)
        {
            return new BlobGcAllowanceState(false, ReasonNone, null);
        }

        var raw = config.AllowUntil?.Trim();
        var hasUntil = !string.IsNullOrEmpty(raw);
        var until = TryParse(raw, out var parsed) ? parsed : (DateTimeOffset?)null;

        if (!config.AllowEmptyReferenceSet)
        {
            // 只给时间戳不给开关：意图不完整，不放行，但要让调用方知道“时间戳被忽略了”
            return new BlobGcAllowanceState(false, hasUntil ? ReasonSwitchOff : ReasonNone, until);
        }

        if (!hasUntil)
        {
            return new BlobGcAllowanceState(false, ReasonUntilMissing, null);
        }

        if (until == null)
        {
            return new BlobGcAllowanceState(false, ReasonUntilInvalid, null);
        }

        return now < until.Value
            ? new BlobGcAllowanceState(true, ReasonWindowActive, until)
            : new BlobGcAllowanceState(false, ReasonWindowExpired, until);
    }

    /// <summary>
    /// 判定当前是否放行；窗口内且本进程没用过才返回 true.
    /// </summary>
    /// <param name="config">回收配置.</param>
    /// <param name="now">当前时间.</param>
    /// <returns>判定结果.</returns>
    public BlobGcAllowanceState Evaluate(BlobGcConfig? config, DateTimeOffset now)
    {
        var state = EvaluateConfig(config, now);
        if (state.Permitted
            && this.consumedUntil.HasValue
            && state.Until.HasValue
            && state.Until.Value == this.consumedUntil.Value)
        {
            return state.ToAlreadyUsed();
        }

        return state;
    }

    /// <summary>
    /// 记下“这个窗口已经被用掉了”.
    /// </summary>
    /// <param name="state">刚用掉的判定结果.</param>
    public void MarkConsumed(BlobGcAllowanceState state)
    {
        if (state.Until.HasValue && state.Reason == ReasonWindowActive)
        {
            this.consumedUntil = state.Until;
        }
    }

    /// <summary>
    /// 时间戳解析：只接受带时区或按 UTC 解释的 ISO 8601，本地时区不猜.
    /// </summary>
    private static bool TryParse(string? raw, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out value);
    }
}