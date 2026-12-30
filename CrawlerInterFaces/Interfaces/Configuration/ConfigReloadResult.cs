// <copyright file="ConfigReloadResult.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration
{
    using System.Collections.Generic;
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 一次"从权威来源重新加载"的结果.
    /// </summary>
    /// <remarks>
    /// <para>之所以要这个类型而不是让 <c>LoadConfigAsync</c> 直接返回配置：加载失败时它以前会退回默认配置，
    /// 于是调用方拿到的永远是一份"非空、看起来正常"的对象，没有地方能表达"这次读失败了、你手上那份才是好的"。</para>
    /// <para>启动时退回默认是对的（没配置也得跑起来）；运行期把用户手配的规则换成默认值则是灾难，
    /// 而 <see cref="KeptPreviousConfig"/> 就是这两种语义的分界。</para>
    /// </remarks>
    public sealed class ConfigReloadResult
    {
        /// <summary>
        /// 表示"没读到文件"的版本号占位值，与 <see cref="ConfigFileRevision.Missing"/> 一致.
        /// </summary>
        public const string MissingRevision = ConfigFileRevision.Missing;

        /// <summary>
        /// 本次是否成功读入并替换了当前配置.
        /// </summary>
        public bool Success { get; init; }

        /// <summary>
        /// 失败时是否保留了重载前的配置（即内存里的配置仍是可用的那一份）.
        /// </summary>
        public bool KeptPreviousConfig { get; init; }

        /// <summary>
        /// 失败原因；成功时为空.
        /// </summary>
        public IReadOnlyList<string> Errors { get; init; } = [];

        /// <summary>
        /// 成功时也可能出现的提示（例如某些键写成 null 已按"未配置"处理）.
        /// </summary>
        public IReadOnlyList<string> Warnings { get; init; } = [];

        /// <summary>
        /// 本次读取时磁盘上那份配置的版本号（失败时同样是文件现状，用于让页面判断"内容过期了"）.
        /// </summary>
        public string Revision { get; init; } = MissingRevision;

        /// <summary>
        /// 破坏性操作（恢复默认、覆盖坏文件）之前留下的原文件备份路径；没做备份时为 <see langword="null"/>.
        /// </summary>
        /// <remarks>
        /// "恢复默认"一次就把用户几十条字段规则、域名白名单、代理配置一起抹掉，而它其实是一次普通点击。
        /// 备份路径要回到调用方，页面能据此告诉用户"原文在哪、怎么撤回"。
        /// </remarks>
        public string? BackupPath { get; init; }

        /// <summary>
        /// 本次重载真正改变了的配置节名（Basic、Parsing、Seeds…）；没变化时为空.
        /// </summary>
        /// <remarks>
        /// 重载以前只回"已重新载入"：用户手改完文件点一下，看不出到底生效了什么。
        /// 节级清单让页面能直接说"这次变的是 Basic 和 Parsing"，也顺手暴露"我只想改一处，结果别处也变了"。
        /// </remarks>
        public IReadOnlyList<string> ChangedSections { get; init; } = [];
    }
}
