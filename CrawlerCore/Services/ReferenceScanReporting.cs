// <copyright file="ReferenceScanReporting.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services;

/// <summary>
/// 解释引用集扫描条数里的 <c>-1</c>：它是"后端不报告"，不是"扫了 0 条".
/// </summary>
/// <remarks>
/// <para>
/// SQL 后端（SQLite / MySQL）用一条 <c>SELECT DISTINCT ContentFile …</c> 直接取全集，
/// 拿不到"逐条读了多少条记录"这个数字，于是统一写 <c>-1</c>（见 <c>ReferenceSetSnapshot.FromPaths</c>）。
/// 控制台命令一直有这句解释，但 HTTP 响应只给裸 <c>-1</c>，
/// 看起来像"一条都没扫到"——而这恰好在"引用集为空"这个最危险的判断旁边，
/// 很容易被误读成"数据库是空的，可以删干净"。
/// </para>
/// <para>
/// 所以给每个对外出口配一句人话，并另给一个布尔量：<c>-1</c> 时 <c>reported=false</c>，
/// 调用方不必自己判断负数。完整性永远看 <c>referenceSetComplete</c> / <c>recordsUnreadable</c>，
/// 不看这个数字。
/// </para>
/// </remarks>
public static class ReferenceScanReporting
{
    /// <summary>
    /// <c>-1</c> 的说明文案.
    /// </summary>
    public const string NotReportedNote =
        "recordsScanned=-1 表示该后端不报告扫描条数（SQL 后端用一条查询取全集），不是“扫了 0 条”；"
        + "引用集是否可信用 referenceSetComplete / recordsUnreadable 判断，不要用这个数字。";

    /// <summary>
    /// 判断后端是否真的报告了扫描条数.
    /// </summary>
    /// <param name="recordsScanned">扫描条数；负数表示不报告.</param>
    /// <returns>报告了返回 true.</returns>
    /// <remarks>
    /// <c>0</c> 是合法值（确实一条记录都没有），只有负数才算"不报告"。
    /// 把 <c>0</c> 也当成不报告会让"空库"这个真实状态失去表达。
    /// </remarks>
    public static bool IsReported(int recordsScanned) => recordsScanned >= 0;

    /// <summary>
    /// 给不报告的场合生成说明；报告了则返回 null（不塞常驻空话）.
    /// </summary>
    /// <param name="recordsScanned">扫描条数.</param>
    /// <returns>说明或 null.</returns>
    public static string? Describe(int recordsScanned) => IsReported(recordsScanned) ? null : NotReportedNote;

    /// <summary>
    /// 生成日志里用的可读文本.
    /// </summary>
    /// <param name="recordsScanned">扫描条数.</param>
    /// <returns>报告了返回数字字符串，否则返回"不报告".</returns>
    public static string DescribeForLog(int recordsScanned) =>
        IsReported(recordsScanned) ? recordsScanned.ToString() : "不报告";
}
