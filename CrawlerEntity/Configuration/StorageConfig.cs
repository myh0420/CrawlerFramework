// <copyright file="StorageConfig.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;

    /// <summary>
    /// 存储配置节，用于配置爬虫爬取数据的存储方式.
    /// </summary>
    public class StorageConfig
    {
        /// <summary>
        /// Gets or sets 存储类型，可选值：FileSystem（文件系统）、Database（数据库）或 None（不存储）.
        /// </summary>
        public string Type { get; set; } = "FileSystem";

        /// <summary>
        /// Gets or sets 文件系统存储路径，当Type为FileSystem时有效.
        /// </summary>
        public string FileSystemPath { get; set; } = CrawlerDefaults.FileSystemDirectory;

        /// <summary>
        /// Gets or sets 数据库连接字符串，当Type为Database时有效.
        /// </summary>
        public string DatabaseConnection { get; set; } = "Data Source=crawler.db";

        /// <summary>
        /// Gets or sets 内容块垃圾回收配置.
        /// </summary>
        public BlobGcConfig BlobGc { get; set; } = new();
    }

    /// <summary>
    /// 内容块自动回收配置.
    /// </summary>
    /// <remarks>
    /// 默认关闭、默认只试运行：自动删文件是破坏性动作，必须由使用方显式打开并确认过一次 dry-run 结果。
    /// </remarks>
    public class BlobGcConfig
    {
        /// <summary>
        /// Gets or sets a value indicating whether 是否开启定时回收.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Gets or sets 回收间隔（小时）.
        /// </summary>
        public int IntervalHours { get; set; } = 24;

        /// <summary>
        /// Gets or sets 启动后延迟多少分钟再跑第一次.
        /// </summary>
        public int InitialDelayMinutes { get; set; } = 5;

        /// <summary>
        /// Gets or sets a value indicating whether 只统计不删除.
        /// </summary>
        public bool DryRun { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether 读到 0 条引用时也允许删除.
        /// </summary>
        public bool AllowEmptyReferenceSet { get; set; }
    }
}