// <copyright file="IReferenceSetDiagnostics.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 可选能力：报告“引用集是怎么枚举出来的”，供破坏性删除判断这份引用集能不能信.
/// </summary>
/// <remarks>
/// <para>只有可能“部分失败”的后端才需要实现。SQL 后端一条查询取全集，失败就整体抛出异常，不存在
/// “拿到一半结果”的状态；文件后端逐条读 JSON，单条失败会被吞掉，就必须实现这个接口。</para>
/// <para>不实现的后端，调用方按“已知完整”处理（沿用原来的行为），不会因为多了这个接口而变严。</para>
/// </remarks>
public interface IReferenceSetDiagnostics
{
    /// <summary>
    /// 枚举被记录引用的内容块路径，并返回扫描数量与读取失败数量.
    /// </summary>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>带诊断信息的引用集快照.</returns>
    Task<ReferenceSetSnapshot> CollectReferenceSetAsync(CancellationToken cancellationToken = default);
}