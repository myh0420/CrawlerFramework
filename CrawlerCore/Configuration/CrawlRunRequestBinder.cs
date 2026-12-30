// <copyright file="CrawlRunRequestBinder.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Text.Json.Serialization;
    using CrawlerFramework.CrawlerEntity.Configuration;

    /// <summary>
    /// 把 <c>POST /api/Monitor/control/start</c> 的请求体叠加到「按 appsettings 生成的运行配置」上.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 存在的理由：请求体以前是「整份替换」。调用方发 <c>{}</c> 时，<see cref="AdvancedCrawlConfiguration"/>
    /// 走构造默认值（超时 30 秒、深度 3、并发 10…），配置页里改的 <c>basic:timeoutSeconds</c> 之类一律不生效，
    /// 于是同一个程序的两条启动入口跑出两套参数：页面按钮（SignalR → <see cref="CrawlRunConfigurationFactory"/>）
    /// 按配置文件跑，脚本调接口按代码默认值跑，日志里的「本轮请求超时：30s」和配置文件写的 2 秒对不上。
    /// </para>
    /// <para>
    /// 现在的口径：以配置文件为基线，请求体里<b>出现过</b>的键才覆盖；没出现的键一律沿用配置文件。
    /// 因此 <c>{}</c> 等于「完全按配置跑」，而 <c>{"timeoutSeconds":5}</c> 只临时改这一项。
    /// </para>
    /// </remarks>
    public static class CrawlRunRequestBinder
    {
        /// <summary>
        /// 请求体里写这些键没有意义：存储方式、连接串、输出目录由 DI 与配置文件决定，不随单次运行变化.
        /// </summary>
        public static readonly string[] NonRunnableKeys =
        [
            nameof(CrawlConfiguration.StorageType),
            nameof(CrawlConfiguration.ConnectionString),
            nameof(CrawlConfiguration.OutputDirectory),
        ];

        private static readonly JsonSerializerOptions MergeOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() },
        };

        /// <summary>
        /// 把请求体叠加到基线上.
        /// </summary>
        /// <param name="baseline">按配置文件生成的运行配置，作为未覆盖字段的来源.</param>
        /// <param name="requestJson">原始请求体文本；空白表示调用方没给任何字段.</param>
        /// <returns>叠加后的配置，以及哪些键真的生效、哪些键被忽略.</returns>
        /// <exception cref="ArgumentException">请求体不是 JSON 对象，或键值类型与配置字段不兼容.</exception>
        public static CrawlRunRequestBinding Combine(AdvancedCrawlConfiguration baseline, string? requestJson)
        {
            ArgumentNullException.ThrowIfNull(baseline);

            var applied = new List<string>();
            var ignored = new List<string>();

            if (string.IsNullOrWhiteSpace(requestJson))
            {
                return new CrawlRunRequestBinding(baseline, applied, ignored);
            }

            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(requestJson);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"请求体不是合法 JSON：{ex.Message}", ex);
            }

            if (parsed is null)
            {
                // 请求体字面量是 null：等同没给字段
                return new CrawlRunRequestBinding(baseline, applied, ignored);
            }

            if (parsed is not JsonObject body)
            {
                throw new ArgumentException("请求体必须是 JSON 对象，例如 {} 或 {\"timeoutSeconds\":10}。");
            }

            var baselineNode = JsonSerializer.SerializeToNode(baseline, MergeOptions) as JsonObject
                ?? throw new InvalidOperationException("运行配置序列化失败，无法叠加请求体。");

            MergeObject(baselineNode, body, prefix: null, isNonRunnable: true, applied, ignored);

            AdvancedCrawlConfiguration merged;
            try
            {
                merged = baselineNode.Deserialize<AdvancedCrawlConfiguration>(MergeOptions)
                    ?? throw new ArgumentException("请求体叠加后为空配置。");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"请求体字段类型不对：{ex.Message}", ex);
            }

            return new CrawlRunRequestBinding(merged, applied, ignored);
        }

        private static void MergeObject(
            JsonObject target,
            JsonObject source,
            string? prefix,
            bool isNonRunnable,
            List<string> applied,
            List<string> ignored)
        {
            foreach (var pair in source)
            {
                var leaf = pair.Key.ToLowerInvariant();
                var fullName = prefix is null ? leaf : $"{prefix}.{leaf}";

                if (isNonRunnable && NonRunnableKeys.Any(k => string.Equals(k, pair.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    // 存储相关键：记下来告诉调用方"写了也不生效"，而不是默默吃掉
                    ignored.Add(fullName);
                    continue;
                }

                var existing = target.FirstOrDefault(p => string.Equals(p.Key, pair.Key, StringComparison.OrdinalIgnoreCase));

                if (existing.Key is null)
                {
                    // 配置里没有这个字段（拼错或本程序不支持的键）：忽略但要回报
                    ignored.Add(fullName);
                    continue;
                }

                if (existing.Value is JsonObject targetChild && pair.Value is JsonObject sourceChild)
                {
                    // 两边都是对象：逐键合并，避免 {"retryPolicy":{"maxRetries":1}} 把配置里的退避节奏清成默认值
                    MergeObject(targetChild, sourceChild, fullName, isNonRunnable: false, applied, ignored);
                    continue;
                }

                target[existing.Key] = pair.Value?.DeepClone();
                applied.Add(fullName);
            }
        }
    }

    /// <summary>
    /// 请求体叠加结果.
    /// </summary>
    /// <param name="Config">叠加后的运行配置.</param>
    /// <param name="AppliedKeys">真正生效的键（camelCase，嵌套用点分隔）.</param>
    /// <param name="IgnoredKeys">被忽略的键：写了不生效的存储字段或未知字段.</param>
    public sealed record CrawlRunRequestBinding(
        AdvancedCrawlConfiguration Config,
        IReadOnlyList<string> AppliedKeys,
        IReadOnlyList<string> IgnoredKeys);
}

