// <copyright file="MaintenanceOutcomes.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Maintenance;

/// <summary>
/// 维护任务上一轮的结果取值.
/// </summary>
/// <remarks>
/// 用常量字符串而不是枚举：这套值会直接出现在 <c>/status</c> 的 JSON 里，
/// 而 <c>System.Text.Json</c> 默认把枚举序列化成数字（要字符串还得挂 converter）。
/// 数字化的 <c>outcome: 2</c> 对读接口的人是零信息，字符串的 <c>ok</c> / <c>blocked</c> 才是。
/// </remarks>
public static class MaintenanceOutcomes
{
    /// <summary>
    /// 正常完成.
    /// </summary>
    public const string Ok = "ok";

    /// <summary>
    /// 本轮跳过（爬虫运行中）.
    /// </summary>
    public const string Skipped = "skipped";

    /// <summary>
    /// 失败，等下一轮重试.
    /// </summary>
    public const string Failed = "failed";

    /// <summary>
    /// 被保护性拒绝：引用集不可信一类，重试不会变好，必须人去判断.
    /// </summary>
    public const string Blocked = "blocked";

    /// <summary>
    /// 配置里没开.
    /// </summary>
    public const string Disabled = "disabled";

    /// <summary>
    /// 当前存储后端不支持这个任务.
    /// </summary>
    public const string Unsupported = "unsupported";
}
