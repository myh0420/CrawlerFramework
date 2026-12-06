// <copyright file="ApiResponseIndexFactory.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerStorage
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using CrawlerFramework.CrawlerEntity.Models;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// 从爬取结果里提取接口捕获、生成索引条目.
    /// </summary>
    /// <remarks>
    /// 文件存储与 SQLite 存储都要做同一件事：把 <c>ExtractedData.apiResponses</c> 里的
    /// 各种形态（强类型列表 / 解析器写入的字典列表 / 从磁盘回读的 JArray）归一成索引条目。
    /// 放在一处是为了避免两边各写一遍、然后只修好其中一边.
    /// </remarks>
    internal static class ApiResponseIndexFactory
    {
        /// <summary>
        /// 索引里每条记录保留的响应体摘要字符数.
        /// </summary>
        internal const int SnippetChars = 240;

        /// <summary>
        /// 从爬取结果里取出捕获的接口列表.
        /// </summary>
        /// <param name="result">爬取结果.</param>
        /// <returns>接口列表；结构无法识别时返回空列表.</returns>
        internal static List<CapturedApiResponse> Extract(CrawlResult? result)
        {
            var extracted = result?.ParseResult?.ExtractedData;
            if (extracted == null || !extracted.TryGetValue("apiResponses", out var raw) || raw == null)
            {
                return [];
            }

            try
            {
                var token = raw as JToken ?? JToken.FromObject(raw);
                if (token is not JArray array || array.Count == 0)
                {
                    return [];
                }

                var list = new List<CapturedApiResponse>(array.Count);
                foreach (var item in array.OfType<JObject>())
                {
                    var parsed = Parse(item);
                    if (parsed != null)
                    {
                        list.Add(parsed);
                    }
                }

                return list;
            }
            catch (Exception)
            {
                // 抓到的结构千奇百怪，索引拿不到就当这次没有接口数据，不影响主流程
                return [];
            }
        }

        /// <summary>
        /// 解析单个接口对象.
        /// </summary>
        /// <param name="item">JSON 对象.</param>
        /// <returns>捕获记录；缺少地址时返回 null.</returns>
        private static CapturedApiResponse? Parse(JObject item)
        {
            var url = ReadString(item, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            return new CapturedApiResponse
            {
                Url = url!,
                StatusCode = ReadInt(item, "status", "statusCode"),
                ContentType = ReadString(item, "contentType") ?? string.Empty,
                Body = ReadString(item, "body") ?? string.Empty,
                OriginalLength = ReadInt(item, "originalLength"),
                IsTruncated = ReadBool(item, "truncated", "isTruncated"),
            };
        }

        /// <summary>
        /// 生成索引条目.
        /// </summary>
        /// <param name="pageUrl">抓到该接口的页面地址.</param>
        /// <param name="item">捕获的接口.</param>
        /// <param name="capturedAt">抓取时间.</param>
        /// <returns>索引条目.</returns>
        internal static ApiResponseIndexEntry CreateEntry(string pageUrl, CapturedApiResponse item, DateTime capturedAt)
        {
            return new ApiResponseIndexEntry
            {
                PageUrl = pageUrl,
                ApiUrl = item.Url,
                StatusCode = item.StatusCode,
                ContentType = item.ContentType,
                OriginalLength = item.OriginalLength,
                IsTruncated = item.IsTruncated,
                BodySnippet = BuildSnippet(item.Body),
                CapturedAt = capturedAt,
            };
        }

        /// <summary>
        /// 把一段 apiResponses JSON 数组转成索引条目.
        /// </summary>
        /// <param name="pageUrl">页面地址.</param>
        /// <param name="capturedAt">抓取时间.</param>
        /// <param name="array">apiResponses 数组.</param>
        /// <returns>索引条目列表.</returns>
        internal static List<ApiResponseIndexEntry> CreateEntries(string pageUrl, DateTime capturedAt, JArray? array)
        {
            var list = new List<ApiResponseIndexEntry>(array?.Count ?? 0);
            if (array == null)
            {
                return list;
            }

            foreach (var item in array.OfType<JObject>())
            {
                var parsed = Parse(item);
                if (parsed != null)
                {
                    list.Add(CreateEntry(pageUrl, parsed, capturedAt));
                }
            }

            return list;
        }

        /// <summary>
        /// 把响应体压成一行摘要，供索引检索用.
        /// </summary>
        /// <param name="body">响应体原文.</param>
        /// <returns>空白折叠后的定长摘要.</returns>
        internal static string BuildSnippet(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(Math.Min(body.Length, SnippetChars));
            var lastWasSpace = false;

            foreach (var ch in body)
            {
                if (builder.Length >= SnippetChars)
                {
                    break;
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (!lastWasSpace && builder.Length > 0)
                    {
                        builder.Append(' ');
                        lastWasSpace = true;
                    }

                    continue;
                }

                builder.Append(ch);
                lastWasSpace = false;
            }

            return builder.ToString().TrimEnd();
        }

        /// <summary>
        /// 取页面地址的域名部分.
        /// </summary>
        /// <param name="pageUrl">页面地址.</param>
        /// <returns>域名；无法解析时为空字符串.</returns>
        internal static string GetPageHost(string pageUrl)
        {
            return Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
        }

        private static string? ReadString(JObject obj, params string[] names)
        {
            foreach (var name in names)
            {
                var value = obj.GetValue(name, StringComparison.OrdinalIgnoreCase)?.Value<string>();
                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }

            return null;
        }

        private static int ReadInt(JObject obj, params string[] names)
        {
            foreach (var name in names)
            {
                var token = obj.GetValue(name, StringComparison.OrdinalIgnoreCase);
                if (token != null && int.TryParse(token.ToString(), out var value))
                {
                    return value;
                }
            }

            return 0;
        }

        private static bool ReadBool(JObject obj, params string[] names)
        {
            foreach (var name in names)
            {
                var token = obj.GetValue(name, StringComparison.OrdinalIgnoreCase);
                if (token != null && bool.TryParse(token.ToString(), out var value))
                {
                    return value;
                }
            }

            return false;
        }
    }
}