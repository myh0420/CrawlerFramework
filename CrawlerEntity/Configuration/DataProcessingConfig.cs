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
}