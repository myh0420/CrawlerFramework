// <copyright file="DraftValidationRequest.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Models
{
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 配置草稿验证请求：只在 <c>POST /api/config/validate</c> 里用来区分"验草稿"和"验当前配置".
    /// </summary>
    public sealed class DraftValidationRequest
    {
        /// <summary>
        /// Gets or sets 待验证的配置草稿；为空表示验证当前生效配置.
        /// </summary>
        public AppCrawlerConfig? Draft { get; set; }
    }
}
