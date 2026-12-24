// CrawlerInterFaces/Interfaces/IRedirectPolicySink.cs
namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

using System;
using System.Collections.Generic;

/// <summary>
/// 重定向"换了主机要不要继续跟"的三种态度.
/// </summary>
public enum CrossHostRedirectPolicy
{
    /// <summary>
    /// 照跟（历史行为）：跨主机只记一条日志，不拦。
    /// </summary>
    Follow = 0,

    /// <summary>
    /// 只跟同主机的跳转；换主机即判确定失败.
    /// </summary>
    SameHost = 1,

    /// <summary>
    /// 只跟到白名单里的主机（含起始主机）；白名单为空等于"拒绝所有跨主机跳转".
    /// </summary>
    AllowList = 2,
}

/// <summary>
/// 策略名的解析与回写（请求体、appsettings、日志共用一套拼写）.
/// </summary>
/// <remarks>
/// 用字符串而不是枚举，是因为 <c>LenientEnumJsonConverter</c> 遇到不认识的值会退回
/// <c>default</c> —— 这里的 <c>default</c> 恰好是 <see cref="CrossHostRedirectPolicy.Follow"/>。
/// 也就是说把 <c>"same-host"</c> 写成 <c>"samehostt"</c> 会变成"照跟"，而这个策略的唯一目的就是限制，
/// 静默退回照跟等于用户以为上了锁、其实门没关。所以本类自己解析，认不出来时由调用方按更严的方向处理。
/// </remarks>
public static class CrossHostRedirectPolicies
{
    /// <summary>照跟.</summary>
    public const string Follow = "follow";

    /// <summary>只跟同主机.</summary>
    public const string SameHost = "same-host";

    /// <summary>只跟白名单主机.</summary>
    public const string AllowList = "allow-list";

    /// <summary>
    /// 解析策略名，接受几种常见写法.
    /// </summary>
    /// <param name="raw">原始文本（可为 null）.</param>
    /// <param name="policy">解析结果.</param>
    /// <returns>写的是已知值则 true；null/空白/未知值返回 false.</returns>
    public static bool TryParse(string? raw, out CrossHostRedirectPolicy policy)
    {
        policy = CrossHostRedirectPolicy.Follow;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var normalized = raw.Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-");
        switch (normalized)
        {
            case Follow:
            case "跟随":
                policy = CrossHostRedirectPolicy.Follow;
                return true;

            case SameHost:
            case "samehost":
            case "same-site":
            case "同主机":
                policy = CrossHostRedirectPolicy.SameHost;
                return true;

            case AllowList:
            case "allowlist":
            case "whitelist":
            case "白名单":
                policy = CrossHostRedirectPolicy.AllowList;
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// 把策略写成配置里用的那个词.
    /// </summary>
    /// <param name="policy">策略.</param>
    /// <returns>配置文本.</returns>
    public static string ToText(CrossHostRedirectPolicy policy) => policy switch
    {
        CrossHostRedirectPolicy.SameHost => SameHost,
        CrossHostRedirectPolicy.AllowList => AllowList,
        _ => Follow,
    };
}

/// <summary>
/// 本轮的重定向策略.
/// </summary>
/// <param name="CrossHostPolicy">
/// 请求体里那串策略名（<c>follow</c> / <c>same-host</c> / <c>allow-list</c>）；
/// <c>null</c> = 没表态，沿用配置里的，再没有就是历史行为 <c>follow</c>.
/// </param>
/// <param name="AllowedHosts">
/// 跨主机白名单，支持 <c>cdn.example.com</c> 与 <c>*.example.com</c>；
/// <c>null</c> / 空 = 没表态，沿用配置里的.
/// </param>
/// <param name="MaxRedirects">单链最大跳数；<c>null</c> = 没表态，沿用配置里的，再没有就是 5.</param>
public sealed record RunRedirectOptions(
    string? CrossHostPolicy = null,
    string[]? AllowedHosts = null,
    int? MaxRedirects = null);

/// <summary>
/// 接收本轮重定向策略的接口.
/// </summary>
/// <remarks>
/// <para>
/// 为什么要有这个接口：跟不跟随（<c>followRedirects</c>）以前是靠 handler 的
/// <c>AllowAutoRedirect</c> 实现的，请求体那个字段没有消费点；改成下载器自己跟之后，
/// 跳转链上的每一跳都由 <c>SendFollowingRedirectsAsync</c> 逐跳决定，而这个循环
/// **只看协议、只看 https→http 降级** —— 跨主机只写一条日志就继续发了。
/// 于是 <c>allowedDomains</c> 只作用于"哪些 URL 能进队列"，管不到"种子页 302 到站外"，
/// 白名单站点照样能把请求打到任意第三方主机上。
/// </para>
/// <para>
/// 三种态度必须是可选的、默认不变：把 <c>allowedDomains</c> 直接套到跳转链上会顺手打断
/// "正文在 CDN 子域"这类正常站点，所以默认仍是 <c>follow</c>，要限制就显式写。
/// </para>
/// </remarks>
public interface IRedirectPolicySink
{
    /// <summary>
    /// 应用本轮重定向策略.
    /// </summary>
    /// <param name="options">本轮策略.</param>
    void ApplyRedirectPolicy(RunRedirectOptions options);
}
