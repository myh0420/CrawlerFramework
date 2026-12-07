// <copyright file="IRawDataMaintenance.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 原始字节的可维护能力：把已入库记录的 <c>RawData</c> 原地置空.
/// </summary>
/// <remarks>
/// <para>单独一个接口而不是塞进 <see cref="IStorageProvider"/>：这是破坏性维护动作，
/// 不是存储的基本职责，MongoDB 后端不实现也不会因此编不过。</para>
/// <para>实现方必须只清原始字节，保留解码后的正文与内容文件引用。</para>
/// </remarks>
public interface IRawDataMaintenance
{
    /// <summary>
    /// 清理历史原始字节.
    /// </summary>
    /// <param name="options">清理参数.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>清理统计.</returns>
    Task<RawDataCleanupResult> ClearRawDataAsync(RawDataCleanupOptions options, CancellationToken cancellationToken = default);
}