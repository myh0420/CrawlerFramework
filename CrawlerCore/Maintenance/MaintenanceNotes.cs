// <copyright file="MaintenanceNotes.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Maintenance;

using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 把"维护任务的配置"翻译成一句人话：这次配置**不会**发生什么.
/// </summary>
/// <remarks>
/// <para>起因：三个维护任务的配置都同时写着"开关"和"上限"，而默认值恰好是"关着"或"只试运行"。
/// 于是配置文件读起来像"已经在管了"：</para>
/// <list type="bullet">
/// <item><c>apiIndexRetention</c>：<c>MaxEntries=100000</c> / <c>RetentionDays=30</c> 看着在裁剪；</item>
/// <item><c>rawDataCleanup</c>：<c>RetentionDays=30</c> / <c>MaxRecords=5000</c> 看着在清；</item>
/// <item><c>blobGc</c>：<c>dryRun=true</c> 会跑会报数，但一个文件都不删；
/// 更隐蔽的是 <c>allowEmptyReferenceSet=true</c> 单独写没有 <c>allowUntil</c> 时等于没放行。</item>
/// </list>
/// <para>共同点：开关状态与上限数值必须合起来读才知道实际会发生什么。这里合成一句话，
/// 写进 <c>/status</c> 的 <c>note</c> 与启动日志，让"空转"在面板上直接可见。</para>
/// <para>只描述不改变：这个类不参与任何清理决策，删不删仍由各自既有逻辑决定；
/// 判定放行窗口用的是纯函数 <see cref="BlobGcAllowanceGate.EvaluateConfig"/>，
/// 不消费"本进程已用过一次"的状态（那不是配置事实，是运行事实）。</para>
/// </remarks>
public static class MaintenanceNotes
{
    /// <summary>
    /// 生成当前接口索引清理配置的说明.
    /// </summary>
    /// <param name="options">配置节（<c>crawlerConfig:Storage:ApiIndexRetention</c>）.</param>
    /// <returns>说明文本；配置为"启用且真删"时返回 null（没有需要提醒的事）.</returns>
    public static string? Describe(ApiIndexRetentionConfig options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.Enabled)
        {
            return $"enabled=false：定时清理不会运行，MaxEntries={options.MaxEntries} 与 "
                + $"RetentionDays={options.RetentionDays} 都不会生效，接口索引只会增长";
        }

        if (options.DryRun)
        {
            return "dryRun=true：会按计划运行并报数，但只统计不删除，接口索引条目不会被真正回收";
        }

        return null;
    }

    /// <summary>
    /// 生成当前历史 RawData 清理配置的说明.
    /// </summary>
    /// <param name="options">配置节（<c>crawlerConfig:Storage:RawDataCleanup</c>）.</param>
    /// <returns>说明文本；配置为"启用且真删"时返回 null.</returns>
    public static string? Describe(RawDataCleanupConfig options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.Enabled)
        {
            return $"enabled=false：定时清理不会运行，RetentionDays={options.RetentionDays} 与 "
                + $"MaxRecords={options.MaxRecords} 都不会生效，已存的原始字节不会被回收";
        }

        if (options.DryRun)
        {
            return "dryRun=true：会按计划运行并报数（selected 是预计清理条数），但不会清掉任何原始字节";
        }

        return null;
    }

    /// <summary>
    /// 生成当前内容块回收配置的说明.
    /// </summary>
    /// <param name="options">配置节（<c>crawlerConfig:Storage:BlobGc</c>）.</param>
    /// <param name="now">当前时间，用于判断 <c>allowUntil</c> 是否还在窗口内.</param>
    /// <returns>说明文本；配置为"启用、真删、且没有无效的放行意图"时返回 null.</returns>
    public static string? Describe(BlobGcConfig options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.Enabled)
        {
            return "enabled=false：定时回收不会运行，blobs 目录里的孤儿块不会被回收，只增不减";
        }

        var parts = new List<string>(2);

        if (options.DryRun)
        {
            parts.Add("dryRun=true：会按计划扫描并报数（orphans 是候选数），但不会删除任何文件");
        }

        // 放行配置"看着开了其实没开"：开关开了缺时间戳、时间戳非法、窗口已过，
        // 以及只给时间戳不给开关（时间戳被忽略）。这些都不影响非空引用集的正常回收，
        // 只说"空引用集这一路仍然会被拦"，避免把人吓成"整个任务都不跑"。
        var allowance = BlobGcAllowanceGate.EvaluateConfig(options, now);
        switch (allowance.Reason)
        {
            case BlobGcAllowanceGate.ReasonUntilMissing:
                parts.Add("allowEmptyReferenceSet=true 但没给 allowUntil，空引用集仍会被拦截（等于没放行）");
                break;
            case BlobGcAllowanceGate.ReasonUntilInvalid:
                parts.Add("allowUntil 不是合法的 ISO 8601 时间戳，空引用集仍会被拦截（按不放行处理）");
                break;
            case BlobGcAllowanceGate.ReasonWindowExpired:
                parts.Add(
                    $"allowUntil={allowance.Until:o} 已过期，空引用集仍会被拦截（过期不顺延，要放行得显式改写）");
                break;
            case BlobGcAllowanceGate.ReasonSwitchOff:
                parts.Add("allowUntil 已配置但 allowEmptyReferenceSet 不为 true，时间戳被忽略，空引用集仍会被拦截");
                break;
            default:
                break;
        }

        return parts.Count == 0 ? null : string.Join("；", parts);
    }
}
