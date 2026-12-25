// <copyright file="BlobDirectoryResolver.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Storage;

/// <summary>
/// 决定内容块（blobs）的根目录：显式配置优先，其次跟随显式配置的数据目录，两者都没表态才回到默认根.
/// </summary>
/// <remarks>
/// <para>
/// 为什么需要这一层：<c>crawlerConfig:Storage:blobDirectory</c> 与 <c>fileSystemPath</c> 原来互不相干。
/// 只配 <c>fileSystemPath</c>（把数据放到数据盘 —— 这是最常见的意图）时，<c>content/</c> 落在数据盘、
/// <c>blobs/</c> 仍落在 <c>%LOCALAPPDATA%</c>：备份只拷数据目录就漏掉全部原始字节，记录里的
/// <c>ContentFile</c> 变成悬空引用；磁盘规划同样失效。
/// </para>
/// <para>
/// 为什么不无条件跟随：没配 <c>fileSystemPath</c> 的部署用的是相对目录 <c>crawler_data</c>，
/// 若把 blobs 一起挪过去，已存在的历史块会在升级后集体找不到。所以只有「显式配了数据目录」才跟随，
/// 没表态就维持原状；确实换了目录的部署由启动日志提示迁移，不自动搬文件。
/// </para>
/// </remarks>
public static class BlobDirectoryResolver
{
    /// <summary>
    /// 跟随数据目录时使用的子目录名.
    /// </summary>
    public const string BlobSubdirectoryName = "blobs";

    /// <summary>
    /// 解析 blobs 根目录.
    /// </summary>
    /// <param name="configuredBlobDirectory">显式配置的 blobs 目录（<c>crawlerConfig:Storage:blobDirectory</c>）.</param>
    /// <param name="configuredFileSystemPath">显式配置的文件存储目录（<c>crawlerConfig:Storage:fileSystemPath</c>）.</param>
    /// <param name="storageType">存储后端类型（<c>crawlerConfig:Storage:type</c>）.</param>
    /// <returns>blobs 根目录；<c>null</c> 表示交给 <see cref="ContentBlobStore"/> 用自己的默认根.</returns>
    public static string? Resolve(
        string? configuredBlobDirectory,
        string? configuredFileSystemPath,
        string? storageType)
    {
        if (!string.IsNullOrWhiteSpace(configuredBlobDirectory))
        {
            return configuredBlobDirectory.Trim();
        }

        if (string.IsNullOrWhiteSpace(configuredFileSystemPath) || !UsesFileSystem(storageType))
        {
            return null;
        }

        // 只有文件存储才有「数据目录」可言：sqlite / mysql / mongo 的 fileSystemPath 不参与落盘，
        // 拿它拼 blobs 会凭空造出一个没人用的目录
        return Path.Combine(configuredFileSystemPath.Trim(), BlobSubdirectoryName);
    }

    /// <summary>
    /// 当前后端是否把内容落在本地目录里.
    /// </summary>
    /// <param name="storageType">存储后端类型；空值按 <c>FileSystem</c> 处理.</param>
    /// <returns>是文件系统后端时为 <c>true</c>.</returns>
    public static bool UsesFileSystem(string? storageType)
    {
        var type = (storageType ?? "FileSystem").Trim().ToLowerInvariant();
        return type is not ("sqlite" or "mysql" or "mongodb" or "mongo");
    }
}
