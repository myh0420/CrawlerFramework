// CrawlerEntity/Configuration/SupplierHostAllowList.cs

namespace CrawlerFramework.CrawlerEntity.Configuration;

using System;
using System.Collections.Generic;

/// <summary>
/// 代理供应商主机白名单的匹配规则（配置校验与请求侧共用同一份实现）.
/// </summary>
/// <remarks>
/// <para>
/// 规则故意做得简单可预测，只有两条：
/// </para>
/// <list type="number">
/// <item><description>完全相等（大小写不敏感）；</description></item>
/// <item><description><c>*.example.com</c> 匹配 <c>example.com</c> 的**任意层级子域**（<c>a.example.com</c>、
/// <c>a.b.example.com</c>），但**不匹配** <c>example.com</c> 本身，也不匹配 <c>notexample.com</c>——
/// 按标签边界判断，不做字符串后缀包含。</description></item>
/// </list>
/// <para>
/// 不存在"空名单 = 拒绝"的语义：空名单表示"只校验协议，不限制主机"。这是兼容默认值，
/// 不是安全默认值，配置文档里必须说清楚。
/// </para>
/// </remarks>
public static class SupplierHostAllowList
{
    /// <summary>
    /// 判断主机是否落在白名单内（空名单 = 放行）.
    /// </summary>
    /// <param name="host">待判断主机（可含结尾点）.</param>
    /// <param name="allowedHosts">白名单.</param>
    /// <returns>是否允许.</returns>
    public static bool IsAllowed(string? host, IReadOnlyCollection<string>? allowedHosts)
    {
        if (allowedHosts == null || allowedHosts.Count == 0)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var candidate = host.Trim().TrimEnd('.');
        foreach (var entry in allowedHosts)
        {
            if (!TryNormalize(entry, out var pattern))
            {
                continue;
            }

            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = pattern[2..];
                if (candidate.Length > suffix.Length + 1
                    && candidate.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            if (string.Equals(candidate, pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 校验并规范化一条白名单项（去空白、转小写、去掉结尾点）.
    /// </summary>
    /// <remarks>
    /// 只接受主机名：不许带协议、端口、路径、userinfo，也不许裸 <c>*</c>。
    /// 这些写法会让白名单"看着配了、实际一条都匹配不上"，比不配更危险。
    /// </remarks>
    /// <param name="entry">原始条目.</param>
    /// <param name="normalized">规范化结果（小写；通配保留 <c>*.</c> 前缀）.</param>
    /// <returns>是否合法.</returns>
    public static bool TryNormalize(string? entry, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var value = entry.Trim().TrimEnd('.').ToLowerInvariant();
        var wildcard = value.StartsWith("*.", StringComparison.Ordinal);
        var host = wildcard ? value[2..] : value;

        if (host.Length == 0 || host.Length > 253 || host.Contains('*'))
        {
            return false;
        }

        foreach (var ch in host)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '.' && ch != '-' && ch != '_')
            {
                return false;
            }
        }

        if (host.StartsWith('.') || host.EndsWith('.') || host.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        normalized = wildcard ? "*." + host : host;
        return true;
    }
}
