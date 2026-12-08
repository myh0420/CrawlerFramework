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

        /// <summary>
        /// Gets or sets 接口索引的保留与清理配置.
        /// </summary>
        public ApiIndexRetentionConfig ApiIndexRetention { get; set; } = new();

        /// <summary>
        /// Gets or sets 历史原始字节（RawData）的清理配置.
        /// </summary>
        public RawDataCleanupConfig RawDataCleanup { get; set; } = new();
    }

    /// <summary>
    /// 历史原始字节清理策略.
    /// </summary>
    /// <remarks>
    /// <para>与索引清理不同，这里清的是原始数据本身：清掉之后无法再从记录里还原压缩前的字节，
    /// 所以默认关闭、默认只试运行。</para>
    /// <para>只影响 <c>RawData</c>，不动解码后的正文（<c>Content</c>）与内容块引用（<c>ContentFile</c>）。</para>
    /// </remarks>
    public class RawDataCleanupConfig
    {
        /// <summary>
        /// Gets or sets a value indicating whether 是否开启定时清理.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Gets or sets 保留天数：处理时间早于该天数的记录才会被清.
        /// </summary>
        public int RetentionDays { get; set; } = 30;

        /// <summary>
        /// Gets or sets 单轮最多处理条数（从最旧的开始）；小于等于 0 表示不限.
        /// </summary>
        public int MaxRecords { get; set; } = 5000;

        /// <summary>
        /// Gets or sets 清理间隔（小时）.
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
    }

    /// <summary>
    /// 接口索引保留策略.
    /// </summary>
    /// <remarks>
    /// 索引只增不改：每抓一页加几条，不清理就会无限长。
    /// 默认关闭、默认只试运行，原因和内容块回收一致——自动删数据必须显式打开。
    /// </remarks>
    public class ApiIndexRetentionConfig
    {
        /// <summary>
        /// Gets or sets a value indicating whether 是否开启定时清理.
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// Gets or sets 保留天数（按抓取时间）.
        /// </summary>
        public int RetentionDays { get; set; } = 30;

        /// <summary>
        /// Gets or sets 最多保留条目数（按抓取时间留最新）；小于等于 0 表示不限.
        /// </summary>
        public int MaxEntries { get; set; } = 100000;

        /// <summary>
        /// Gets or sets 清理间隔（小时）.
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
        /// <remarks>
        /// 这个开关单独写 <c>true</c> 已经不再放行，必须同时给 <see cref="AllowUntil"/>：
        /// 永久开着的“空引用也照删”是自毁开关，误配一次之后每一轮都在删。
        /// </remarks>
        public bool AllowEmptyReferenceSet { get; set; }

        /// <summary>
        /// Gets or sets 空引用集放行的截止时间（ISO 8601，推荐带 Z）.
        /// </summary>
        /// <remarks>
        /// <para>只有当前时间早于该时间点、且 <see cref="AllowEmptyReferenceSet"/> 为 true 时才放行；
        /// 到点自动失效，不顺延、不自动续期；同一进程内同一个时间戳只用一次。</para>
        /// <para>形如 <c>2026-12-09T10:00:00Z</c>。解析失败按“不放行”处理。</para>
        /// </remarks>
        public string? AllowUntil { get; set; }
    }
}