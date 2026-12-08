// <copyright file="DedupPolicyResolver.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Dedup
{
    using System;
    using System.Collections.Generic;
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 把"全局去重设置 + 站点例外规则"解析成"这一个 URL 该用哪套参数".
    /// </summary>
    /// <remarks>
    /// <para>规则按列表顺序匹配，第一条命中的生效。这样"具体站点在前、通配在后"的写法天然可用，
    /// 不需要额外的优先级字段——有优先级字段就有"两个同优先级谁赢"的问题。</para>
    /// <para>命中规则里没填的字段继承全局值，所以"只想给一个站点换阈值"只需写两行。</para>
    /// <para>站点匹配同时覆盖自身与子域：写 <c>example.com</c> 会匹配
    /// <c>example.com</c> 与 <c>www.example.com</c>，写 <c>*.example.com</c> 效果相同。
    /// 反过来"只匹配根域、不含子域"的写法刻意不支持——真实站点几乎不会只想要根域。</para>
    /// </remarks>
    public sealed class DedupPolicyResolver
    {
        private readonly bool defaultEnabled;
        private readonly int defaultMinChars;
        private readonly bool defaultGroupByHost;
        private readonly IReadOnlyList<DedupHostRule> rules;
        private readonly List<string> warnings = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="DedupPolicyResolver"/> class.
        /// </summary>
        /// <param name="settings">运行级数据清洗设置.</param>
        public DedupPolicyResolver(DataCleaningSettings? settings)
        {
            settings ??= new DataCleaningSettings();
            this.defaultEnabled = settings.RemoveDuplicateContent;
            this.defaultMinChars = Math.Max(0, settings.MinDuplicateChars);
            this.defaultGroupByHost = IsHostScope(settings.DedupScope);
            if (!string.IsNullOrWhiteSpace(settings.DedupScope) && !IsKnownScope(settings.DedupScope))
            {
                this.warnings.Add($"去重范围 \"{settings.DedupScope}\" 无法识别，按 global 处理（可选：global / host）");
            }

            this.rules = settings.DedupHostRules ?? Array.Empty<DedupHostRule>();
            foreach (var rule in this.rules)
            {
                if (!string.IsNullOrWhiteSpace(rule.Scope) && !IsKnownScope(rule.Scope))
                {
                    this.warnings.Add($"站点 {rule.Host} 的去重范围 \"{rule.Scope}\" 无法识别，按 global 处理");
                }
            }
        }

        /// <summary>
        /// Gets 配置里无法识别的取值，启动时打一次日志即可.
        /// </summary>
        /// <remarks>
        /// 不抛异常：一个拼错的 scope 不该让整轮抓取起不来，
        /// 但也绝不能悄悄当成默认值——那样用户会以为配置生效了。
        /// </remarks>
        public IReadOnlyList<string> Warnings => this.warnings;

        /// <summary>
        /// Gets 已配置的站点规则数量.
        /// </summary>
        public int RuleCount => this.rules.Count;

        /// <summary>
        /// 解析某个 URL 适用的去重策略.
        /// </summary>
        /// <param name="url">页面 URL，解析不出站点时按全局规则处理.</param>
        /// <returns>该页的去重策略.</returns>
        public DedupPolicy Resolve(string? url)
        {
            var host = ExtractHost(url);
            foreach (var rule in this.rules)
            {
                if (!HostMatches(rule.Host, host))
                {
                    continue;
                }

                var scope = string.IsNullOrWhiteSpace(rule.Scope) ? null : rule.Scope.Trim();
                var groupByHost = scope == null
                    ? this.defaultGroupByHost
                    : (IsKnownScope(scope) ? IsHostScope(scope) : this.defaultGroupByHost);

                return new DedupPolicy(
                    rule.Enabled ?? this.defaultEnabled,
                    rule.MinDuplicateChars.HasValue ? Math.Max(0, rule.MinDuplicateChars.Value) : this.defaultMinChars,
                    groupByHost,
                    rule.Host);
            }

            return new DedupPolicy(this.defaultEnabled, this.defaultMinChars, this.defaultGroupByHost, null);
        }

        private static bool IsKnownScope(string? scope) =>
            string.Equals(scope, "global", StringComparison.OrdinalIgnoreCase)
            || string.Equals(scope, "host", StringComparison.OrdinalIgnoreCase);

        private static bool IsHostScope(string? scope) =>
            string.Equals(scope, "host", StringComparison.OrdinalIgnoreCase);

        private static string ExtractHost(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return string.Empty;
            }

            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
        }

        private static bool HostMatches(string ruleHost, string host)
        {
            var rule = (ruleHost ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
            if (rule.Length == 0 || host.Length == 0)
            {
                return false;
            }

            if (rule.StartsWith("*.", StringComparison.Ordinal))
            {
                rule = rule.Substring(2);
            }

            return host.Equals(rule, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + rule, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 单个页面适用的去重策略.
    /// </summary>
    /// <param name="Enabled">是否参与去重.</param>
    /// <param name="MinChars">参与去重的最小正文字符数.</param>
    /// <param name="GroupByHost">是否按站点分表（false 表示跨站点共用一个指纹表）.</param>
    /// <param name="MatchedRule">命中的站点规则（null 表示用的是全局设置）.</param>
    public readonly record struct DedupPolicy(bool Enabled, int MinChars, bool GroupByHost, string? MatchedRule);
}