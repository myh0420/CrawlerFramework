// <copyright file="RawDataCleanupOptions.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 历史 RawData 清理参数：按处理时间与本次条数上限，把已入库记录的原始字节置空.
/// </summary>
/// <remarks>
/// <para>与索引清理不同，这里动的是原始数据本身：清掉之后无法再从记录里还原压缩前的字节，
/// 所以默认只跑 dry-run，并且不提供"按大小"以外的自动触发。</para>
/// <para>只清 <c>RawData</c> 字段，不动 <c>Content</c>（解码后的正文）与 <c>ContentFile</c>
/// （blobs 引用）——后者可能是二进制页面的唯一副本。</para>
/// </remarks>
public sealed class RawDataCleanupOptions
{
    /// <summary>
    /// Gets or sets 处理时间早于该时间的记录会被清理；为 null 表示不限时间（清全部）.
    /// </summary>
    public DateTime? CutoffUtc { get; set; }

    /// <summary>
    /// Gets or sets 本次最多处理多少条（按处理时间从旧到新取）；小于等于 0 表示不限.
    /// </summary>
    /// <remarks>
    /// 分批是为了避免一次改掉几十万行：文件后端要重写整份 JSON，SQL 后端要一次持锁跑完.
    /// </remarks>
    public int MaxRecords { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 只统计不删除.
    /// </summary>
    public bool DryRun { get; set; } = true;
}