// <copyright file="MaintenanceConfirmScopes.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services;

using System.Globalization;

/// <summary>
/// 破坏性维护动作的确认范围（scope）：把"这次到底要删什么"编码成字符串.
/// </summary>
/// <remarks>
/// <para>为什么不能只绑 target：<c>days=30</c> 换 <c>days=3650</c>、<c>max=5000</c> 换 <c>max=0</c>（不限）
/// 是完全不同的一次删除，但 target 一模一样。令牌若只绑 target，等于一张令牌可以授权任意规模的删除。</para>
/// <para>所以 scope 里带上"决定删多少"的两个参数：
/// <c>raw-data:cleanup:days=30:max=5000</c>。参数一致才认，改一个就要求重新换令牌。</para>
/// <para>规范化口径：<c>days &lt; 1</c> 按 30 天（与端点行为一致）；
/// <c>max &lt;= 0</c> 表示为不限，统一写成 <c>all</c>，避免 <c>0</c> / <c>-1</c> 两种写法各自成 scope。</para>
/// </remarks>
public static class MaintenanceConfirmScopes
{
    /// <summary>清理历史 RawData 的范围前缀.</summary>
    public const string RawDataCleanupPrefix = "raw-data:cleanup";

    /// <summary>裁剪接口索引的范围前缀.</summary>
    public const string ApiIndexPrunePrefix = "api-index:prune";

    /// <summary>合并运维入口的范围前缀.</summary>
    public const string MaintenanceCleanupPrefix = "maintenance:cleanup";

    /// <summary>
    /// 历史 RawData 清理的范围.
    /// </summary>
    /// <param name="retentionDays">保留天数（调用方已按端点口径把 &lt;1 归一到 30）.</param>
    /// <param name="maxRecords">单轮最多处理条数；&lt;=0 表示不限.</param>
    /// <returns>确认范围字符串.</returns>
    public static string RawDataCleanup(int retentionDays, int maxRecords)
    {
        return $"{RawDataCleanupPrefix}:days={NormalizeDays(retentionDays)}:max={NormalizeMax(maxRecords)}";
    }

    /// <summary>
    /// 接口索引裁剪的范围.
    /// </summary>
    /// <param name="retentionDays">保留天数.</param>
    /// <param name="maxEntries">最多保留条数；&lt;=0 表示不限.</param>
    /// <returns>确认范围字符串.</returns>
    public static string ApiIndexPrune(int retentionDays, int maxEntries)
    {
        return $"{ApiIndexPrunePrefix}:days={NormalizeDays(retentionDays)}:max={NormalizeMax(maxEntries)}";
    }

    /// <summary>
    /// 合并运维入口的范围.
    /// </summary>
    /// <param name="target">执行对象（all / rawdata / blobs，调用方已归一为小写）.</param>
    /// <param name="retentionDays">保留天数（只对 RawData 段有意义）.</param>
    /// <param name="maxRecords">单轮最多处理条数.</param>
    /// <param name="allowEmptyReferenceSet">是否允许空引用集也删（只对 blobs 段有意义）.</param>
    /// <returns>确认范围字符串.</returns>
    public static string MaintenanceCleanup(
        string target,
        int retentionDays,
        int maxRecords,
        bool allowEmptyReferenceSet)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);

        // target=rawdata 时 allowEmptyReferenceSet 不参与任何判断，放进 scope 只会让令牌莫名其妙地对不上
        var flag = allowEmptyReferenceSet ? "true" : "false";
        return $"{MaintenanceCleanupPrefix}:{target}:days={NormalizeDays(retentionDays)}:max={NormalizeMax(maxRecords)}:allowEmpty={flag}";
    }

    /// <summary>
    /// 天数归一：&lt;1 按 30 天（与端点一致），其余按原值.
    /// </summary>
    /// <param name="days">天数.</param>
    /// <returns>归一后的天数文本.</returns>
    private static string NormalizeDays(int days)
    {
        return (days < 1 ? 30 : days).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 条数归一：&lt;=0 统一写成 <c>all</c>.
    /// </summary>
    /// <param name="max">条数上限.</param>
    /// <returns>归一后的文本.</returns>
    private static string NormalizeMax(int max)
    {
        return max > 0 ? max.ToString(CultureInfo.InvariantCulture) : "all";
    }
}
