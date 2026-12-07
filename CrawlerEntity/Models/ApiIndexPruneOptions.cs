// <copyright file="ApiIndexPruneOptions.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 接口索引清理参数：按保留期与条数上限裁剪.
/// </summary>
/// <remarks>
/// 索引是派生数据，删掉不会丢原始响应（仍在 content 文件或 ExtractedData 里），
/// 所以这里不做"先备份"那一层，但保留 <see cref="DryRun"/>，便于先看会删多少条.
/// </remarks>
public sealed class ApiIndexPruneOptions
{
    /// <summary>
    /// Gets or sets 早于该时间的条目会被删除.
    /// </summary>
    public DateTime CutoffUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Gets or sets 最多保留的条目数（按抓取时间留最新）；小于等于 0 表示不限.
    /// </summary>
    public int MaxEntries { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 只统计会删多少条，不真正删除.
    /// </summary>
    public bool DryRun { get; set; }
}