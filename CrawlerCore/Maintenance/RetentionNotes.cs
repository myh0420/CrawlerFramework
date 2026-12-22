// <copyright file="RetentionNotes.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Maintenance;

using CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 把"接口索引清理的配置"翻译成一句人话：这次配置**不会**发生什么.
/// </summary>
/// <remarks>
/// <para>起因：<c>ApiIndexRetentionConfig</c> 默认 <c>Enabled=false</c> 且 <c>DryRun=true</c>，
/// 而 <c>MaxEntries=100000</c> / <c>RetentionDays=30</c> 看起来像"已经在管了"。实际是：</para>
/// <list type="bullet">
/// <item><c>Enabled=false</c> → 后台循环根本不跑，两个上限一个都不生效，索引只增不减；</item>
/// <item><c>Enabled=true</c> + <c>DryRun=true</c> → 会跑、会算、会报 <c>cleared=N</c>，但一条都不删。</item>
/// </list>
/// <para>这两种情况在面板上只表现为两个布尔值，人得自己在脑子里合起来算。这里合成一句话，
/// 写进 <c>/status</c> 的 <c>note</c> 与启动日志。</para>
/// <para>只描述不改变：这个类不参与任何清理决策，删不删仍由既有逻辑决定。</para>
/// </remarks>
public static class RetentionNotes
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
}
