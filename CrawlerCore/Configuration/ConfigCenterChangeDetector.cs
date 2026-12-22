// <copyright file="ConfigCenterChangeDetector.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Configuration;

using CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 判断请求体是否试图改动 <c>ConfigCenter</c> 段——这一段**只能通过配置文件改，改了要重启**.
/// </summary>
/// <remarks>
/// <para>为什么需要它：<c>ConfigCenter</c> 决定"配置从哪里读"，它在进程启动时由
/// <c>ConfigServiceFactory</c> 一次性选定（文件还是 Consul）。写路径只合并
/// <c>crawlerConfig</c> / <c>logging</c> / <c>allowedHosts</c> 三段，<c>ConfigCenter</c> 既不写入、
/// 也不会热更新——于是通过 <c>POST /api/config</c> 改它就成了**静默无效**：接口回 <c>{"success":true}</c>，
/// 实际什么都没发生，直到有人改文件重启才发现"我明明在页面上改过"。</para>
/// <para>这里把静默无效换成明确拒绝：查出差异就返回 <c>400</c> 并点名改哪几个字段，
/// 让调用方去改文件 + 重启，而不是以为改成功了。</para>
/// <para>只报字段路径，**不回报 token 的值**（哪怕只是回显也算泄露）。</para>
/// </remarks>
public static class ConfigCenterChangeDetector
{
    /// <summary>
    /// 列出 <paramref name="incoming"/> 相对 <paramref name="current"/> 改了哪些字段.
    /// </summary>
    /// <param name="current">进程当前在用的配置中心段（可为 null，按默认实例比较）.</param>
    /// <param name="incoming">请求体里的配置中心段（可为 null，按默认实例比较）.</param>
    /// <returns>差异描述（形如 <c>configCenter.consul.address</c>）；没有差异时返回空列表.</returns>
    public static IReadOnlyList<string> DescribeChanges(ConfigCenterConfig? current, ConfigCenterConfig? incoming)
    {
        var before = current ?? new ConfigCenterConfig();
        var after = incoming ?? new ConfigCenterConfig();
        var consulBefore = before.Consul ?? new ConsulConfig();
        var consulAfter = after.Consul ?? new ConsulConfig();

        var changes = new List<string>();

        if (before.Enabled != after.Enabled)
        {
            changes.Add($"configCenter.enabled: {before.Enabled} -> {after.Enabled}");
        }

        if (!string.Equals(before.Type, after.Type, StringComparison.Ordinal))
        {
            changes.Add($"configCenter.type: {Show(before.Type)} -> {Show(after.Type)}");
        }

        if (!string.Equals(consulBefore.Address, consulAfter.Address, StringComparison.Ordinal))
        {
            changes.Add($"configCenter.consul.address: {Show(consulBefore.Address)} -> {Show(consulAfter.Address)}");
        }

        if (!string.Equals(consulBefore.ConfigPrefix, consulAfter.ConfigPrefix, StringComparison.Ordinal))
        {
            changes.Add($"configCenter.consul.configPrefix: {Show(consulBefore.ConfigPrefix)} -> {Show(consulAfter.ConfigPrefix)}");
        }

        if (consulBefore.RefreshIntervalSeconds != consulAfter.RefreshIntervalSeconds)
        {
            changes.Add($"configCenter.consul.refreshIntervalSeconds: {consulBefore.RefreshIntervalSeconds} -> {consulAfter.RefreshIntervalSeconds}");
        }

        if (!string.Equals(consulBefore.Datacenter, consulAfter.Datacenter, StringComparison.Ordinal))
        {
            changes.Add($"configCenter.consul.datacenter: {Show(consulBefore.Datacenter)} -> {Show(consulAfter.Datacenter)}");
        }

        if (!string.Equals(consulBefore.Token, consulAfter.Token, StringComparison.Ordinal))
        {
            // 只报"改了"，绝不回显 token 本身
            changes.Add("configCenter.consul.token: 已设置的值被修改");
        }

        return changes;
    }

    private static string Show(string? value) => string.IsNullOrEmpty(value) ? "(空)" : value;
}
