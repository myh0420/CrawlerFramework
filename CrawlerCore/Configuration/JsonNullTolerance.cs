// <copyright file="JsonNullTolerance.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Configuration;

using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// 把 JSON 里值为 <c>null</c> 的属性按"未配置"处理：读之前先摘掉，让属性的默认值生效.
/// </summary>
/// <remarks>
/// <para>为什么需要它：<c>JsonConfigService</c> 走 <c>System.Text.Json</c> 反序列化，和 15.37 修的
/// <c>ConfigurationBinder</c> 完全是两条路。实测 <c>"maxEntries": null</c>（<c>int</c> 属性）会抛
/// <c>JsonException</c>，而 <see cref="JsonConfigService.LoadConfigAsync"/> 的外层 catch 会把它当成
/// "整个文件坏了"——直接返回 <c>CreateDefaultConfig()</c>，于是**用户写的所有配置一起变成默认值**，
/// 只有日志里留一行 Error。这比崩溃更隐蔽：服务起来了，跑的是另一套参数。</para>
/// <para>口径与 15.37 保持一致：只摘 <c>null</c>。<c>""</c> / <c>0</c> / <c>false</c> 都是有人特意写的值，
/// 一律保留；<c>"abc"</c> 这种非空非法值仍然让它抛（那是写错了）。</para>
/// <para>刻意不动数组里的 <c>null</c> 元素：摘掉元素会悄悄改变数组长度与下标语义，收益不明、风险更大。
/// 数组元素该不该有 null 是数据问题，不是配置容错问题。</para>
/// </remarks>
public static class JsonNullTolerance
{
    /// <summary>
    /// 摘掉对象里值为 <c>null</c> 的属性，返回新的 JSON 文本.
    /// </summary>
    /// <param name="json">原始 JSON 文本.</param>
    /// <param name="removedPaths">被摘掉的属性路径（形如 <c>$.CrawlerConfig.Storage.apiIndexRetention.maxEntries</c>）.</param>
    /// <returns>摘完之后的 JSON 文本；没有 <c>null</c> 时原样返回输入.</returns>
    /// <exception cref="JsonException">输入不是合法 JSON 时抛出（由调用方按"文件坏了"处理）.</exception>
    public static string StripNulls(string json, out IReadOnlyList<string> removedPaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var node = JsonNode.Parse(json);
        if (node == null)
        {
            removedPaths = [];
            return json;
        }

        var removed = new List<string>();
        Strip(node, "$", removed);

        removedPaths = removed;
        return removed.Count == 0 ? json : node.ToJsonString();
    }

    private static void Strip(JsonNode? node, string path, List<string> removed)
    {
        if (node is not JsonObject obj)
        {
            return;
        }

        // 先取键的快照再删：边枚举边改 JsonObject 会抛
        foreach (var key in obj.Select(p => p.Key).ToList())
        {
            var child = obj[key];
            var childPath = path + "." + key;

            if (child == null)
            {
                obj.Remove(key);
                removed.Add(childPath);
                continue;
            }

            Strip(child, childPath, removed);
        }
    }
}
