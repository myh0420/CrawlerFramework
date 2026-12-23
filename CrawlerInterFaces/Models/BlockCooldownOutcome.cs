// <copyright file="BlockCooldownOutcome.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Models;

using System;

/// <summary>
/// 一次封禁冷却的结算结果：谁决定了这个时长、有没有被上限压住.
/// </summary>
/// <remarks>
/// 之所以不只返回一个 <see cref="TimeSpan"/>：调用方要打日志说清"站点要求 30 秒但我们按
/// 上限 600 秒/配置 15 秒执行"，光有最终值无法区分这三种来源，日志就会写成"按 15 秒冷却"
/// 而看不出站点其实要求 30 秒。
/// </remarks>
public readonly struct BlockCooldownOutcome
{
    /// <summary>
    /// 未生效（退避被关闭、域名为空、或没有进入冷却）.
    /// </summary>
    public static readonly BlockCooldownOutcome None = default;

    /// <summary>
    /// Initializes a new instance of the <see cref="BlockCooldownOutcome"/> class.
    /// </summary>
    /// <param name="effective">实际生效的冷却时长.</param>
    /// <param name="configuredSeconds">按配置（base × multiplier^n）算出的秒数.</param>
    /// <param name="requestedSeconds">站点在 Retry-After 里要求的秒数，没有则为 null.</param>
    /// <param name="clampedByMax">站点要求是否被 <c>MaxCooldownSeconds</c> 压下来了.</param>
    public BlockCooldownOutcome(
        TimeSpan effective,
        double configuredSeconds,
        double? requestedSeconds,
        bool clampedByMax)
    {
        this.Effective = effective;
        this.ConfiguredSeconds = configuredSeconds;
        this.RequestedSeconds = requestedSeconds;
        this.ClampedByMax = clampedByMax;
    }

    /// <summary>
    /// Gets 实际生效的冷却时长.
    /// </summary>
    public TimeSpan Effective { get; }

    /// <summary>
    /// Gets 按配置算出的冷却秒数.
    /// </summary>
    public double ConfiguredSeconds { get; }

    /// <summary>
    /// Gets 站点在 <c>Retry-After</c> 里要求的秒数（未收敛），没有则为 null.
    /// </summary>
    public double? RequestedSeconds { get; }

    /// <summary>
    /// Gets a value indicating whether 站点要求被冷却上限压下来了.
    /// </summary>
    public bool ClampedByMax { get; }

    /// <summary>
    /// Gets a value indicating whether 这次冷却时长是被站点要求抬高的.
    /// </summary>
    public bool RaisedByServer =>
        this.RequestedSeconds is { } requested && requested > this.ConfiguredSeconds;
}
