// CrawlerEntity/Configuration/SupplierHostAllowList.cs

namespace CrawlerFramework.CrawlerEntity.Configuration;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// 代理供应商白名单的匹配规则（配置校验与请求侧共用同一份实现）.
/// </summary>
/// <remarks>
/// <para>
/// 条目形如 <c>host</c> 或 <c>host:port</c>（可带 <c>*.</c> 前缀），规则故意做得简单可预测：
/// </para>
/// <list type="number">
/// <item><description>完全相等（大小写不敏感）；</description></item>
/// <item><description><c>*.example.com</c> 匹配 <c>example.com</c> 的**任意层级子域**（<c>a.example.com</c>、
/// <c>a.b.example.com</c>），但**不匹配** <c>example.com</c> 本身，也不匹配 <c>notexample.com</c>——
/// 按标签边界判断，不做字符串后缀包含。</description></item>
/// <item><description>不带端口 = 该主机的**任意端口**；带端口 = 只允许该端口（默认端口也算出来比：
/// <c>https://a.com</c> 的端口是 443，写 <c>a.com:8443</c> 不匹配它）。</description></item>
/// </list>
/// <para>
/// 端口为什么必须参与判定：白名单管的是"允许访问哪个服务"，而 <c>host</c> 加上不同端口可以是完全不同的东西
/// （同机上的 <c>:9200</c> 是 Elasticsearch、<c>:2375</c> 是 Docker API）。只比主机名，等于只要有一个域名指过来，
/// 这台机器上所有暴露的 HTTP 服务都进了白名单范围。
/// </para>
/// <para>
/// 不存在"空名单 = 拒绝"的语义：空名单表示"只校验协议，不限制主机与端口"。这是兼容默认值，
/// 不是安全默认值，配置文档里必须说清楚。
/// </para>
/// </remarks>
public static class SupplierHostAllowList
{
    /// <summary>
    /// 判断主机与端口是否落在白名单内（空名单 = 放行）.
    /// </summary>
    /// <param name="host">待判断主机（可含结尾点）.</param>
    /// <param name="port">实际端口（取自 <see cref="Uri.Port"/> 或连接端点）.</param>
    /// <param name="allowedHosts">白名单.</param>
    /// <returns>是否允许.</returns>
    public static bool IsAllowed(string? host, int port, IReadOnlyCollection<string>? allowedHosts)
        => Match(host, port, allowedHosts) is SupplierHostMatch.Any
            or SupplierHostMatch.Exact
            or SupplierHostMatch.Wildcard;

    /// <summary>
    /// 判断主机与端口命中白名单的哪一类（精确 / 通配 / 端口不符 / 不限）.
    /// </summary>
    /// <remarks>
    /// 分类必须能区分"精确点名"和"通配覆盖"：前者是用户明确指定的主机，后者只保证域名归属，
    /// 不保证这个具体子域解析到哪里——DNS rebinding 正是从这里进来的，所以"通配命中"还要再做解析结果校验。
    /// 两者同时命中时按**精确**算，宁可放宽也不让用户"写死了名字还被拦"。
    /// <para>
    /// <see cref="SupplierHostMatch.PortMismatch"/> 单独成一类而不是并进 <see cref="SupplierHostMatch.None"/>：
    /// 两者的处置都是拒绝，但错误信息必须能分开——"主机不在白名单"会把人引去改主机名，而真正该改的是端口。
    /// </para>
    /// </remarks>
    /// <param name="host">待判断主机（可含结尾点）.</param>
    /// <param name="port">实际端口.</param>
    /// <param name="allowedHosts">白名单.</param>
    /// <returns>命中类别.</returns>
    public static SupplierHostMatch Match(string? host, int port, IReadOnlyCollection<string>? allowedHosts)
    {
        if (allowedHosts == null || allowedHosts.Count == 0)
        {
            return SupplierHostMatch.Any;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            return SupplierHostMatch.None;
        }

        var candidate = host.Trim().TrimEnd('.');
        var wildcardHit = false;
        var portMismatch = false;
        var exactPortMismatch = false;

        foreach (var entry in allowedHosts)
        {
            if (!TryParseEntry(entry, out var pattern, out var entryPort))
            {
                continue;
            }

            var hostHit = pattern.StartsWith("*.", StringComparison.Ordinal)
                ? IsWildcardSubdomain(candidate, pattern[2..])
                : string.Equals(candidate, pattern, StringComparison.OrdinalIgnoreCase);

            if (!hostHit)
            {
                continue;
            }

            if (entryPort.HasValue && entryPort.Value != port)
            {
                portMismatch = true;
                if (!pattern.StartsWith("*.", StringComparison.Ordinal))
                {
                    exactPortMismatch = true;
                }

                continue;
            }

            if (!pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                return SupplierHostMatch.Exact;
            }

            wildcardHit = true;
        }

        if (wildcardHit)
        {
            return SupplierHostMatch.Wildcard;
        }

        // 精确点名但端口不符 → 报端口，别报"主机不在白名单"
        return portMismatch && exactPortMismatch ? SupplierHostMatch.PortMismatch : SupplierHostMatch.None;
    }

    /// <summary>
    /// 校验并规范化一条白名单项（去空白、转小写、去掉结尾点、端口去前导零）.
    /// </summary>
    /// <remarks>
    /// 只接受 <c>host</c> / <c>host:port</c>（可带 <c>*.</c> 前缀）：不许带协议、路径、userinfo、查询串，
    /// 也不许裸 <c>*</c>。这些写法会让白名单"看着配了、实际一条都匹配不上"，比不配更危险。
    /// <para>
    /// IPv6 字面量（<c>[::1]:8080</c>）不支持：这个白名单从第一版起就只认主机名，IPv6 里必须靠方括号
    /// 才能与端口分隔，语义容易配错。显式拒绝比"看起来支持然后静默错配"安全。
    /// </para>
    /// </remarks>
    /// <param name="entry">原始条目.</param>
    /// <param name="normalized">规范化结果（小写；通配保留 <c>*.</c> 前缀；有端口则附 <c>:port</c>）.</param>
    /// <returns>是否合法.</returns>
    public static bool TryNormalize(string? entry, out string normalized)
    {
        normalized = string.Empty;
        if (!TryParseEntry(entry, out var pattern, out var port))
        {
            return false;
        }

        normalized = port.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{pattern}:{port.Value}")
            : pattern;

        return true;
    }

    /// <summary>
    /// 拆解一条白名单项为「主机模式 + 可选端口」.
    /// </summary>
    /// <param name="entry">原始条目.</param>
    /// <param name="pattern">规范化主机模式（小写，通配保留 <c>*.</c>）.</param>
    /// <param name="port">端口；<c>null</c> 表示不限端口.</param>
    /// <returns>是否合法.</returns>
    public static bool TryParseEntry(string? entry, out string pattern, out int? port)
    {
        pattern = string.Empty;
        port = null;

        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var value = entry.Trim().TrimEnd('.');
        if (value.Contains('*') && !value.StartsWith("*.", StringComparison.Ordinal))
        {
            return false;
        }

        var colon = value.LastIndexOf(':');
        if (colon >= 0)
        {
            // 多个冒号只可能是 IPv6 字面量（或写错了）：不支持，显式拒绝
            if (value.IndexOf(':') != colon)
            {
                return false;
            }

            var portText = value[(colon + 1)..];
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort)
                || parsedPort is < 1 or > 65535)
            {
                return false;
            }

            port = parsedPort;
            value = value[..colon];
        }

        var wildcard = value.StartsWith("*.", StringComparison.Ordinal);
        var host = (wildcard ? value[2..] : value).ToLowerInvariant();

        if (host.Length == 0 || host.Length > 253)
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

        pattern = wildcard ? "*." + host : host;
        return true;
    }

    private static bool IsWildcardSubdomain(string candidate, string suffix)
        => candidate.Length > suffix.Length + 1
            && candidate.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 主机命中的白名单类别.
/// </summary>
public enum SupplierHostMatch
{
    /// <summary>
    /// 不在白名单内（拒绝）.
    /// </summary>
    None = 0,

    /// <summary>
    /// 白名单为空：只校验协议，不限制主机与端口（兼容默认值）.
    /// </summary>
    Any = 1,

    /// <summary>
    /// 精确点名（用户写死了这个主机）.
    /// </summary>
    Exact = 2,

    /// <summary>
    /// 被 <c>*.suffix</c> 通配覆盖（只保证域名归属，不保证解析到哪）.
    /// </summary>
    Wildcard = 3,

    /// <summary>
    /// 主机在名单内，但端口不是该条目允许的端口（拒绝，错误信息与"主机不在名单"区分开）.
    /// </summary>
    PortMismatch = 4,
}
