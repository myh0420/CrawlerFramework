// <copyright file="RobotsTxt.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Robots
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 表示 robots.txt 文件的解析结果.
    /// </summary>
    public class RobotsTxt
    {
        /// <summary>
        /// 存储解析后的robots.txt规则列表.
        /// </summary>
        private readonly List<RobotsRule> rules;

        /// <summary>
        /// 按 User-agent 分组记录的 Crawl-delay 声明.
        /// </summary>
        private readonly List<CrawlDelayEntry> crawlDelays;

        /// <summary>
        /// Initializes a new instance of the <see cref="RobotsTxt"/> class.
        /// 初始化 <see cref="RobotsTxt"/> 类的新实例.
        /// </summary>
        /// <param name="content">robots.txt 文件的内容.</param>
        public RobotsTxt(string content)
        {
            this.rules = ParseContent(content, out var delays);
            this.crawlDelays = delays;
        }

        /// <summary>
        /// 取该 UA 适用的 Crawl-delay（站点要求的两次请求最小间隔）.
        /// </summary>
        /// <param name="userAgent">用户代理，默认 <c>*</c>.</param>
        /// <returns>声明了则返回间隔，未声明返回 <c>null</c>.</returns>
        /// <remarks>
        /// 同一个 UA 组里出现多个 <c>Crawl-delay</c> 时取**最大**值：这类矛盾声明没有标准答案，
        /// 取大是唯一不会让站点觉得被超速的选择。精确 UA 组优先于 <c>*</c> 组。
        /// </remarks>
        public TimeSpan? GetCrawlDelay(string userAgent = "*")
        {
            return this.GetCrawlDelayFor(userAgent) ?? this.GetCrawlDelayFor("*");
        }

        /// <summary>
        /// 检查 URL 是否被允许.
        /// </summary>
        /// <param name="url">要检查的 URL.</param>
        /// <param name="userAgent">用户代理. 默认值为 "*".</param>
        /// <returns>如果 URL 被允许，则为 true；否则为 false.</returns>
        public bool IsAllowed(string url, string userAgent = "*")
        {
            var path = new Uri(url).AbsolutePath;
            var applicableRules = this.rules.Where(r =>
                r.UserAgent == "*" || r.UserAgent.Equals(userAgent, StringComparison.OrdinalIgnoreCase));

            foreach (var rule in applicableRules)
            {
                if (path.StartsWith(rule.Path))
                {
                    return rule.Allow;
                }
            }

            return true; // 默认允许
        }

        /// <summary>
        /// 解析 robots.txt 文件内容.
        /// </summary>
        /// <param name="content">robots.txt 文件的内容.</param>
        /// <param name="crawlDelays">解析出的 Crawl-delay 声明.</param>
        /// <returns>解析后的规则列表.</returns>
        private static List<RobotsRule> ParseContent(string content, out List<CrawlDelayEntry> crawlDelays)
        {
            var rules = new List<RobotsRule>();
            crawlDelays = new List<CrawlDelayEntry>();
            var lines = content.Split('\n');
            string currentUserAgent = "*";

            foreach (var line in lines)
            {
                var trimmed = line.Trim();

                // 注释与空行先剔掉：`Crawl-delay: 5 # 保守值` 这种行不剔，TryParse 会直接失败
                var commentIndex = trimmed.IndexOf('#');
                if (commentIndex >= 0)
                {
                    trimmed = trimmed[..commentIndex].Trim();
                }

                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (trimmed.StartsWith("User-agent:", StringComparison.OrdinalIgnoreCase))
                {
                    currentUserAgent = trimmed[11..].Trim();
                }
                else if (trimmed.StartsWith("Crawl-delay:", StringComparison.OrdinalIgnoreCase))
                {
                    // 单位是秒，允许小数（0.5 这类写法在真实站点上存在）
                    var raw = trimmed[12..].Trim();
                    if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                        && seconds > 0
                        && seconds <= 86400)
                    {
                        crawlDelays.Add(new CrawlDelayEntry
                        {
                            UserAgent = currentUserAgent,
                            Delay = TimeSpan.FromSeconds(seconds),
                        });
                    }
                }
                else if (trimmed.StartsWith("Disallow:", StringComparison.OrdinalIgnoreCase))
                {
                    var path = trimmed[9..].Trim();
                    rules.Add(new RobotsRule { UserAgent = currentUserAgent, Path = path, Allow = false });
                }
                else if (trimmed.StartsWith("Allow:", StringComparison.OrdinalIgnoreCase))
                {
                    var path = trimmed[6..].Trim();
                    rules.Add(new RobotsRule { UserAgent = currentUserAgent, Path = path, Allow = true });
                }
            }

            return rules;
        }

        /// <summary>
        /// 取某个 UA 自己那一组里声明的最大 Crawl-delay，不看 <c>*</c> 组.
        /// </summary>
        /// <param name="userAgent">用户代理.</param>
        /// <returns>声明了则返回间隔，否则 <c>null</c>.</returns>
        private TimeSpan? GetCrawlDelayFor(string userAgent)
        {
            TimeSpan? best = null;
            foreach (var entry in this.crawlDelays)
            {
                if (!entry.UserAgent.Equals(userAgent, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (best == null || entry.Delay > best.Value)
                {
                    best = entry.Delay;
                }
            }

            return best;
        }

        /// <summary>
        /// 一条 <c>Crawl-delay</c> 声明.
        /// </summary>
        private sealed class CrawlDelayEntry
        {
            /// <summary>
            /// Gets or sets 声明所属的 User-agent.
            /// </summary>
            public string UserAgent { get; set; } = "*";

            /// <summary>
            /// Gets or sets 声明的最小请求间隔.
            /// </summary>
            public TimeSpan Delay { get; set; }
        }
    }
}