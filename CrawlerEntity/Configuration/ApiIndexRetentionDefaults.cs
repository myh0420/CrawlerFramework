// <copyright file="ApiIndexRetentionDefaults.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    /// <summary>
    /// 接口索引条数上限的后端相关默认值.
    /// </summary>
    /// <remarks>
    /// <para>同一个上限对两种后端不是一个概念：SQL 后端把条目存在表里，多留只是多占磁盘；
    /// 文件后端把整份索引读进 <c>ConcurrentDictionary</c> 常驻内存，一条大约 3.3KB 私有内存
    /// （实测：5 万条约 178MB、10 万条约 334MB），所以同一个 10 万在文件后端是 300MB 级别的常驻开销。</para>
    /// <para>因此默认值按后端分开，但**只在用户没显式配置时生效**：显式写下的数字永远照用，
    /// 否则调参会被悄悄改掉。</para>
    /// </remarks>
    public static class ApiIndexRetentionDefaults
    {
        /// <summary>
        /// 文件后端的默认条数上限：实测约 178MB 常驻内存，且首查约 1.7 秒.
        /// </summary>
        public const int FileSystemMaxEntries = 50_000;

        /// <summary>
        /// SQL 后端的默认条数上限：条目在表里，内存不随条数线性增长.
        /// </summary>
        public const int DatabaseMaxEntries = 100_000;

        /// <summary>
        /// 收敛条数上限.
        /// </summary>
        /// <param name="configuredMaxEntries">配置里绑出来的值（未配置时等于类型的默认值）.</param>
        /// <param name="explicitlyConfigured">配置里是否显式写了 <c>maxEntries</c>.</param>
        /// <param name="fileSystemBackend">是否为文件后端.</param>
        /// <returns>实际生效的条数上限；小于等于 0 表示不限，原样返回.</returns>
        public static int ResolveMaxEntries(int configuredMaxEntries, bool explicitlyConfigured, bool fileSystemBackend)
        {
            if (explicitlyConfigured)
            {
                return configuredMaxEntries;
            }

            return fileSystemBackend ? FileSystemMaxEntries : DatabaseMaxEntries;
        }
    }
}