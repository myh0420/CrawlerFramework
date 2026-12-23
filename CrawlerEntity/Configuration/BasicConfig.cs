// <copyright file="BasicConfig.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;

    // 配置子节类

    /// <summary>
    /// 基础配置节.
    /// </summary>
    public class BasicConfig
    {
        /// <summary>
        /// Gets or sets 最大并发任务数.
        /// </summary>
        public int MaxConcurrentTasks { get; set; } = 10;

        /// <summary>
        /// Gets or sets 最大深度.
        /// </summary>
        public int MaxDepth { get; set; } = 3;

        /// <summary>
        /// Gets or sets 最大页面数.
        /// </summary>
        public int MaxPages { get; set; } = 1000;

        /// <summary>
        /// Gets or sets 请求延迟.
        /// </summary>
        public TimeSpan RequestDelay { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>
        /// Gets or sets 单个域名允许的最大并发请求数.
        /// </summary>
        /// <remarks>
        /// MaxConcurrentTasks 是全局工作线程数；同一域名的并发由这个值单独限制，
        /// 否则多线程会同时打同一个站，既容易触发风控，也不受 RequestDelay 约束。
        /// </remarks>
        public int PerDomainMaxConcurrency { get; set; } = 2;

        /// <summary>
        /// Gets or sets 请求超时时间.
        /// </summary>
        public int TimeoutSeconds { get; set; } = 30;

        /// <summary>
        /// Gets or sets a value indicating whether 是否遵守 robots.txt.
        /// </summary>
        public bool RespectRobotsTxt { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether 是否遵守 robots.txt 里的 Crawl-delay.
        /// </summary>
        /// <remarks>
        /// 开启时，该域名的最小请求间隔取 <see cref="RequestDelay"/> 与站点声明值中的较大者。
        /// 关掉它等于"我不管站点要求的节奏"，只有在自己已经把 requestDelay 调到足够慢时才该这么做。
        /// </remarks>
        public bool RespectCrawlDelay { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether 是否遵循重定向.
        /// </summary>
        public bool FollowRedirects { get; set; } = true;
    }
}