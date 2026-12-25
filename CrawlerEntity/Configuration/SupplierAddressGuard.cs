// CrawlerEntity/Configuration/SupplierAddressGuard.cs

namespace CrawlerFramework.CrawlerEntity.Configuration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;

/// <summary>
/// 供应商主机的解析结果校验：挡住"通配白名单 + DNS 指向内网"这条 SSRF 路.
/// </summary>
/// <remarks>
/// <para>
/// 主机白名单（<see cref="SupplierHostAllowList"/>）只判断字符串，判断不了"这个名字现在解析到哪"。
/// <c>*.example.com</c> 放行了 <c>evil.example.com</c>，而攻击者完全可以让它解析到 <c>127.0.0.1</c>
/// 或 <c>169.254.169.254</c>——即 DNS rebinding / 域名指向内网的经典形态。
/// </para>
/// <para>
/// 这里的取舍：**精确点名的放行，通配覆盖的要求公网**。
/// 用户在 <c>supplierAllowedHosts</c> 里写死 <c>127.0.0.1</c> 就是明确要在本机拉列表（本地开发、内网部署），
/// 拦掉只会让人去关掉整个白名单；但通配只表达"这些子域归供应商"，不该顺带把内网也授权了。
/// </para>
/// <para>
/// 纯静态、无 IO：地址分类和判定必须能脱离网络单测。
/// </para>
/// </remarks>
public static class SupplierAddressGuard
{
    /// <summary>
    /// 判断一个 IP 是否属于"不该由通配白名单访问"的地址段.
    /// </summary>
    /// <remarks>
    /// 覆盖私网、环回、链路本地、CGNAT、组播、保留段与文档段；IPv4-mapped IPv6 按内嵌的 IPv4 判断
    /// （<c>::ffff:127.0.0.1</c> 与 <c>127.0.0.1</c> 必须同罪）。
    /// </remarks>
    /// <param name="address">待判断地址.</param>
    /// <returns>是否属于受限地址.</returns>
    public static bool IsPrivateOrReserved(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            return IsPrivateOrReserved(address.MapToIPv4());
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any))
            {
                return true;
            }

            var v6 = address.GetAddressBytes();

            // fc00::/7（唯一本地）
            if ((v6[0] & 0xFE) == 0xFC)
            {
                return true;
            }

            // fe80::/10（链路本地）
            if (v6[0] == 0xFE && (v6[1] & 0xC0) == 0x80)
            {
                return true;
            }

            // ff00::/8（组播）
            if (v6[0] == 0xFF)
            {
                return true;
            }

            // 2001:db8::/32（文档段）
            if (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0D && v6[3] == 0xB8)
            {
                return true;
            }

            return false;
        }

        var b = address.GetAddressBytes();

        // 0.0.0.0/8
        if (b[0] == 0)
        {
            return true;
        }

        // 10/8、127/8
        if (b[0] == 10 || b[0] == 127)
        {
            return true;
        }

        // 100.64/10（CGNAT）
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
        {
            return true;
        }

        // 169.254/16（链路本地，云元数据 169.254.169.254 就在这里）
        if (b[0] == 169 && b[1] == 254)
        {
            return true;
        }

        // 172.16/12
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
        {
            return true;
        }

        // 192.168/16
        if (b[0] == 192 && b[1] == 168)
        {
            return true;
        }

        // 192.0.0/24、192.0.2/24、198.51.100/24、203.0.113/24（协议保留 / 文档段）
        if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2))
        {
            return true;
        }

        if (b[0] == 198 && b[1] == 51 && b[2] == 100)
        {
            return true;
        }

        if (b[0] == 203 && b[1] == 0 && b[2] == 113)
        {
            return true;
        }

        // 198.18/15（基准测试）
        if (b[0] == 198 && (b[1] == 18 || b[1] == 19))
        {
            return true;
        }

        // 224/4 组播、240/4 保留（含 255.255.255.255）
        return b[0] >= 224;
    }

    /// <summary>
    /// 按白名单命中类别判定解析结果是否可用.
    /// </summary>
    /// <param name="match">白名单命中类别.</param>
    /// <param name="host">主机名（只用于错误信息，不参与判断）.</param>
    /// <param name="addresses">解析得到的地址.</param>
    /// <returns>判定结果.</returns>
    public static SupplierAddressDecision Check(
        SupplierHostMatch match,
        string? host,
        IReadOnlyList<IPAddress>? addresses)
    {
        if (match == SupplierHostMatch.Exact)
        {
            // 明确点名的主机不做地址限制：用户已经说了"就它"（本地开发、内网部署靠这条）
            return SupplierAddressDecision.Allow(addresses ?? []);
        }

        if (match == SupplierHostMatch.None)
        {
            return SupplierAddressDecision.Deny($"供应商主机 {host} 不在白名单内（crawlerConfig:Proxy:supplierAllowedHosts）");
        }

        if (match == SupplierHostMatch.PortMismatch)
        {
            // 主机在名单内、端口不对：这是拒绝，不能落到"通配命中 + 公网校验"那条路上
            return SupplierAddressDecision.Deny(
                $"供应商主机 {host} 的端口不在白名单允许范围内（条目可写 host:port，crawlerConfig:Proxy:supplierAllowedHosts）");
        }

        if (addresses == null || addresses.Count == 0)
        {
            // 解析不出地址就是不可用：宁可不更新，也别让连接层自己再解析一次（那次解析不受控）
            return SupplierAddressDecision.Deny($"供应商主机 {host} 解析不到任何地址");
        }

        // 通配命中或白名单为空：只要有一个地址落进受限段就整体拒绝。
        // 不做"挑出公网的那个连"——混合解析正是 rebinding 的常用手法，容忍一半等于没拦。
        foreach (var address in addresses)
        {
            if (IsPrivateOrReserved(address))
            {
                var reason = match == SupplierHostMatch.Any
                    ? $"供应商主机 {host} 解析到非公网地址 {address}（supplierAllowedHosts 为空时默认只允许公网地址；需要访问内网请把该主机精确写进 supplierAllowedHosts）"
                    : $"供应商主机 {host} 解析到非公网地址 {address}（通配白名单只允许公网地址；需要访问内网请把该主机精确写进 supplierAllowedHosts）";
                return SupplierAddressDecision.Deny(reason);
            }
        }

        return SupplierAddressDecision.Allow(addresses.Distinct().ToArray());
    }
}

/// <summary>
/// 供应商地址判定结果.
/// </summary>
public sealed class SupplierAddressDecision
{
    private SupplierAddressDecision(bool allowed, string? error, IReadOnlyList<IPAddress> addresses)
    {
        this.Allowed = allowed;
        this.Error = error;
        this.Addresses = addresses;
    }

    /// <summary>
    /// Gets a value indicating whether 是否允许连接.
    /// </summary>
    public bool Allowed { get; }

    /// <summary>
    /// Gets 拒绝原因；允许时为 null.
    /// </summary>
    public string? Error { get; }

    /// <summary>
    /// Gets 允许连接的地址（校验通过时非空；精确/不限时原样返回）.
    /// </summary>
    public IReadOnlyList<IPAddress> Addresses { get; }

    /// <summary>
    /// 放行.
    /// </summary>
    /// <param name="addresses">地址.</param>
    /// <returns>判定结果.</returns>
    public static SupplierAddressDecision Allow(IReadOnlyList<IPAddress> addresses)
        => new(true, null, addresses);

    /// <summary>
    /// 拒绝.
    /// </summary>
    /// <param name="error">原因.</param>
    /// <returns>判定结果.</returns>
    public static SupplierAddressDecision Deny(string error)
        => new(false, error, []);
}
