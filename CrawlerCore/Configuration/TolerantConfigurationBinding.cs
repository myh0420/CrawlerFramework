// <copyright file="TolerantConfigurationBinding.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Configuration;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// 配置绑定的容错入口：把 <c>null</c> / 空串当成"这个键没写"，而不是当成一次失败的类型转换.
/// </summary>
/// <remarks>
/// <para>背景（实测）：appsettings 里写 <c>"maxEntries": null</c> 会让整个 Monitor 起不来——
/// 配置提供程序把它折叠成空字符串，<c>ConfigurationBinder</c> 拿空串去转 <c>int</c> 抛
/// <c>InvalidOperationException</c>，宿主直接 <c>Hosting failed to start</c>。
/// 而文档写的是"不写这个键就用默认值"，读者自然会用 <c>null</c> 表达同一件事。</para>
/// <para>容错范围刻意划得很窄：<b>只放过空值</b>。写成 <c>"abc"</c> 这种非空非法值仍然抛异常——
/// 那是人写错了，早失败比静默用默认值好。这个区分是本类唯一的设计判断。</para>
/// <para>为什么不是"整节不要了"：只摘掉空的那个叶子键，同级其它键照常绑定。
/// 否则一处手抖会把整节配置一起丢掉，那比崩溃更难查。</para>
/// </remarks>
public static class TolerantConfigurationBinding
{
    /// <summary>
    /// 把配置节里值为 null / 空白的叶子键去掉后绑定；没有空值时行为与 <c>section.Get&lt;T&gt;()</c> 完全一致.
    /// </summary>
    /// <typeparam name="T">配置类型.</typeparam>
    /// <param name="configuration">应用配置.</param>
    /// <param name="path">配置节路径.</param>
    /// <param name="logger">用于把"哪些键被当成没写"说出来；可为 null.</param>
    /// <returns>绑定结果；整节缺失时返回 null（与 <c>Get&lt;T&gt;()</c> 一致）.</returns>
    public static T? GetTolerant<T>(this IConfiguration configuration, string path, ILogger? logger = null)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var pairs = configuration.GetSection(path).AsEnumerable(makePathsRelative: true).ToList();
        if (pairs.Count == 0)
        {
            return null;
        }

        // AsEnumerable 会把"分节节点"也列出来，它们的 Value 天生就是 null（比如 Foo:Bar 之上的 Foo），
        // 不能把节点当成"空值配置"报出来，否则一条警告里全是层级名，真正写错的键反而看不见
        var sectionNodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pairs)
        {
            var index = pair.Key.LastIndexOf(':');
            while (index > 0)
            {
                sectionNodes.Add(pair.Key.Substring(0, index));
                index = pair.Key.LastIndexOf(':', index - 1);
            }
        }

        var blankKeys = pairs
            .Where(p => !sectionNodes.Contains(p.Key) && string.IsNullOrWhiteSpace(p.Value))
            .Select(p => p.Key)
            .ToList();

        if (blankKeys.Count == 0)
        {
            return configuration.GetSection(path).Get<T>();
        }

        logger?.LogWarning(
            "配置 {Path} 里 {Count} 个键的值为 null 或空串，按“未配置”处理（走默认值）：{Keys}。"
            + "这不是报错，但说明配置文件里有该删没删的行",
            path,
            blankKeys.Count,
            string.Join("、", blankKeys));

        // 重新拼一份只少了空值的配置再绑：ConfigurationBinder 看到"键不存在"会保留类型自己的默认值，
        // 看到空串才会抛。必须 makePathsRelative 的键 + 同一路径前缀，否则嵌套对象会整体丢
        var kept = pairs
            .Where(p => sectionNodes.Contains(p.Key) || !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => new KeyValuePair<string, string?>(p.Key, p.Value));

        var cleaned = new ConfigurationBuilder()
            .AddInMemoryCollection(kept)
            .Build();

        // 整节都是空值时，摘完就只剩一棵空树：ConfigurationBinder 对"没有任何子键"的节点返回 null，
        // 而调用方要的是"全默认值"的实例，所以这里补一个默认对象
        return cleaned.Get<T>() ?? new T();
    }
}
