// <copyright file="DataProcessingConfig.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;

    /// <summary>
    /// 数据处理配置节.
    /// </summary>
    public class DataProcessingConfig
    {
        /// <summary>
        /// Gets or sets a value indicating whether 是否移除重复内容.
        /// </summary>
        /// <remarks>
        /// 同一轮抓取里内容指纹相同的页只保留一份正文，其余页只留元数据与 <c>duplicateOf</c>。
        /// </remarks>
        public bool RemoveDuplicateContent { get; set; } = true;

        /// <summary>
        /// Gets or sets 参与去重的最小正文字符数（默认 256）.
        /// </summary>
        /// <remarks>
        /// 短页面（错误页、跳转页）容易天然撞指纹，判成重复会掩盖真实的抓取问题。
        /// </remarks>
        public int MinDuplicateChars { get; set; } = 256;

        /// <summary>
        /// Gets or sets 去重的比较范围：<c>global</c>（默认，跨站点共用一个指纹表）或 <c>host</c>（按站点分表）.
        /// </summary>
        /// <remarks>
        /// 默认沿用旧行为"全局"，因为改成按站点会改变已有任务的结果；
        /// 但同步转载、多语言镜像、共用模板的站点之间撞指纹是真事，
        /// 这类场景应该显式设成 <c>host</c>。
        /// </remarks>
        public string DedupScope { get; set; } = "global";

        /// <summary>
        /// Gets or sets 按站点的去重例外规则，按列表顺序匹配，第一条命中的生效.
        /// </summary>
        /// <remarks>
        /// 用来给单个站点换阈值（大站正文长、小站正文短）、关掉某个站点的去重，
        /// 或者只让某几个站点按 <c>host</c> 分表。命中规则未填的字段继承全局值。
        /// </remarks>
        public List<DedupHostRuleConfig> DedupHostRules { get; set; } = new List<DedupHostRuleConfig>();

        /// <summary>
        /// Gets or sets a value indicating whether 是否移除脚本和样式.
        /// </summary>
        public bool RemoveScriptsAndStyles { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether 是否归一化文本.
        /// </summary>
        public bool NormalizeText { get; set; } = true;

        /// <summary>
        /// Gets or sets 最小内容长度.
        /// </summary>
        public int MinContentLength { get; set; } = 100;
    }

    /// <summary>
    /// 单个站点的去重规则.
    /// </summary>
    /// <remarks>
    /// <c>Host</c> 支持 <c>example.com</c>（同时匹配其子域）与 <c>*.example.com</c> 两种写法，
    /// 比较时忽略大小写与末尾点。
    /// </remarks>
    public class DedupHostRuleConfig
    {
        /// <summary>
        /// Gets or sets 站点名，例如 <c>example.com</c> 或 <c>*.example.com</c>.
        /// </summary>
        public string Host { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 该站点是否参与去重；<c>null</c> 表示继承全局开关.
        /// </summary>
        public bool? Enabled { get; set; }

        /// <summary>
        /// Gets or sets 该站点的最小正文字符数；<c>null</c> 表示继承全局值.
        /// </summary>
        public int? MinDuplicateChars { get; set; }

        /// <summary>
        /// Gets or sets 该站点的比较范围（<c>global</c> / <c>host</c>）；<c>null</c> 表示继承全局值.
        /// </summary>
        public string? Scope { get; set; }
    }
}