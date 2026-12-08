// <copyright file="MarkdownExporter.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Export
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerEntity.Models;
    using Microsoft.Extensions.Logging;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// Markdown 导出器：把爬取结果写成一份可以直接读、也可以直接交给下游的 .md 文档.
    /// </summary>
    /// <remarks>
    /// 与 json/csv 的定位不同：那份数据是给程序用的，这份是给人看的。
    /// 所以正文只放预览（<see cref="BodyPreviewChars"/> 字符），完整内容仍在存储里，
    /// 避免一页几万字把文档撑到打不开.
    /// </remarks>
    public sealed class MarkdownExporter : IDataExporter
    {
        /// <summary>
        /// 每条记录正文预览的最大字符数.
        /// </summary>
        private const int BodyPreviewChars = 800;

        private readonly ILogger<MarkdownExporter>? logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="MarkdownExporter"/> class.
        /// </summary>
        /// <param name="logger">日志记录器实例（可选）.</param>
        public MarkdownExporter(ILogger<MarkdownExporter>? logger = null)
        {
            this.logger = logger;
        }

        /// <inheritdoc/>
        public string SupportedFormat => "md";

        /// <inheritdoc/>
        /// <summary>
        /// 将数据异步导出为 Markdown 文件.
        /// </summary>
        /// <typeparam name="T">数据项类型.</typeparam>
        /// <param name="data">要导出的数据集合.</param>
        /// <param name="filePath">目标文件路径.</param>
        /// <returns>是否导出成功.</returns>
        public async Task<bool> ExportAsync<T>(IEnumerable<T> data, string filePath)
        {
            if (data == null)
            {
                this.logger?.LogError("数据集合为空，无法导出为 Markdown");
                return false;
            }

            if (string.IsNullOrWhiteSpace(filePath))
            {
                this.logger?.LogError("文件路径为空，无法导出为 Markdown");
                return false;
            }

            try
            {
                var items = data.ToList();
                var builder = new StringBuilder();
                builder.Append("# 抓取结果\n\n");
                builder.Append(CultureInfo.InvariantCulture, $"- 导出时间：{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC\n");
                builder.Append(CultureInfo.InvariantCulture, $"- 记录数：{items.Count}\n\n");

                for (var i = 0; i < items.Count; i++)
                {
                    builder.Append("---\n\n");
                    this.AppendItem(builder, items[i], i + 1);
                }

                var directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // 不写 BOM：带 BOM 的 md 在部分编辑器里开头会多一个不可见字符
                await File.WriteAllTextAsync(filePath, builder.ToString(), new UTF8Encoding(false));

                this.logger?.LogInformation("Markdown 导出成功，{Count} 条记录，文件路径: {FilePath}", items.Count, filePath);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                this.logger?.LogError(ex, "Markdown 导出失败，文件路径: {FilePath}", filePath);
                return false;
            }
        }

        /// <summary>
        /// 追加一条记录.
        /// </summary>
        /// <typeparam name="T">数据项类型.</typeparam>
        /// <param name="builder">输出缓冲.</param>
        /// <param name="item">数据项.</param>
        /// <param name="index">序号.</param>
        private void AppendItem<T>(StringBuilder builder, T item, int index)
        {
            if (item is not CrawlResult result)
            {
                // 非爬取结果：按 JSON 代码块输出，保证不丢信息也不假装知道结构
                builder.Append(CultureInfo.InvariantCulture, $"## {index}. 记录 {index}\n\n");
                builder.Append("```json\n");
                builder.Append(JsonConvert.SerializeObject(item, Formatting.Indented));
                builder.Append("\n```\n\n");
                return;
            }

            var title = string.IsNullOrWhiteSpace(result.ParseResult?.Title)
                ? result.Request?.Url ?? "(无标题)"
                : result.ParseResult!.Title.Trim();

            builder.Append(CultureInfo.InvariantCulture, $"## {index}. {EscapeInline(title)}\n\n");

            var url = result.Request?.Url ?? string.Empty;
            builder.Append(CultureInfo.InvariantCulture, $"- URL：`{url}`\n");
            builder.Append(CultureInfo.InvariantCulture, $"- 状态：{result.DownloadResult?.StatusCode}（{(result.DownloadResult?.IsSuccess == true ? "成功" : "失败")}）\n");

            if (!string.IsNullOrWhiteSpace(result.DownloadResult?.ContentType))
            {
                builder.Append(CultureInfo.InvariantCulture, $"- 内容类型：{result.DownloadResult!.ContentType}\n");
            }

            builder.Append(CultureInfo.InvariantCulture, $"- 内容长度：{result.DownloadResult?.ContentLength ?? 0} 字符\n");

            // 内容指纹：没有原始字节的部署里，这是唯一能判断"这条记录的内容有没有变"的依据
            if (!string.IsNullOrWhiteSpace(result.DownloadResult?.ContentSha256))
            {
                builder.Append(CultureInfo.InvariantCulture, $"- 内容 SHA256：`{result.DownloadResult!.ContentSha256}`\n");
            }

            builder.Append(CultureInfo.InvariantCulture, $"- 下载耗时：{result.DownloadResult?.DownloadTimeMs ?? 0} ms\n");

            if (result.ProcessedAt != default)
            {
                builder.Append(CultureInfo.InvariantCulture, $"- 处理时间：{result.ProcessedAt:yyyy-MM-dd HH:mm:ss} UTC\n");
            }

            // 去重后的记录正文是空的：不写这一行，读者会以为抓取失败
            var duplicateOf = ReadDuplicateOf(result);
            if (!string.IsNullOrWhiteSpace(duplicateOf))
            {
                builder.Append(CultureInfo.InvariantCulture, $"- 重复内容：与 `{EscapeInline(duplicateOf!)}` 相同，正文未重复存储\n");
            }

            if (result.ParseResult?.Links is { Count: > 0 } links)
            {
                builder.Append(CultureInfo.InvariantCulture, $"- 出链数：{links.Count}\n");
            }

            if (!string.IsNullOrWhiteSpace(result.DownloadResult?.ErrorMessage))
            {
                builder.Append(CultureInfo.InvariantCulture, $"- 错误：{EscapeInline(result.DownloadResult!.ErrorMessage!)}\n");
            }

            builder.Append('\n');

            var body = result.ParseResult?.TextContent;
            if (!string.IsNullOrWhiteSpace(body))
            {
                var preview = body!.Trim();
                var truncated = preview.Length > BodyPreviewChars;
                if (truncated)
                {
                    preview = preview[..BodyPreviewChars];
                }

                builder.Append("正文预览：\n\n");
                foreach (var line in preview.Split('\n'))
                {
                    var text = line.Trim();
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    builder.Append("> ").Append(text).Append('\n');
                }

                if (truncated)
                {
                    builder.Append("\n> …（已截断，完整正文见存储）\n");
                }

                builder.Append('\n');
            }

            var apis = ExtractApiResponses(result);
            if (apis.Count > 0)
            {
                builder.Append(CultureInfo.InvariantCulture, $"捕获的后台接口（{apis.Count}）：\n\n");
                builder.Append("| 接口 | 状态 | 长度 |\n| --- | --- | --- |\n");
                foreach (var api in apis)
                {
                    builder.Append(CultureInfo.InvariantCulture, $"| `{EscapeCell(api.Url)}` | {api.Status} | {api.Length} |\n");
                }

                builder.Append('\n');
            }
        }

        /// <summary>
        /// 从解析结果里读出"重复内容来源"的 URL，没有则返回 null.
        /// </summary>
        /// <param name="result">爬取结果.</param>
        /// <returns>首个持有相同内容的 URL；不是重复页时为空.</returns>
        private static string? ReadDuplicateOf(CrawlResult result)
        {
            var extracted = result.ParseResult?.ExtractedData;
            if (extracted == null || !extracted.TryGetValue("duplicateOf", out var raw) || raw == null)
            {
                return null;
            }

            return raw switch
            {
                string text => text,
                JValue value => value.Value<string>(),
                _ => null,
            };
        }

        /// <summary>
        /// 从解析结果里读出捕获的接口，供文档里列一张小表.
        /// </summary>
        /// <param name="result">爬取结果.</param>
        /// <returns>接口列表；没有时为空.</returns>
        private static List<(string Url, string Status, string Length)> ExtractApiResponses(CrawlResult result)
        {
            var list = new List<(string Url, string Status, string Length)>();
            var extracted = result.ParseResult?.ExtractedData;
            if (extracted == null || !extracted.TryGetValue("apiResponses", out var raw) || raw == null)
            {
                return list;
            }

            try
            {
                var token = raw as JToken ?? JToken.FromObject(raw);
                if (token is not JArray array)
                {
                    return list;
                }

                foreach (var item in array.OfType<JObject>().Take(20))
                {
                    var url = item.GetValue("url", StringComparison.OrdinalIgnoreCase)?.ToString();
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        continue;
                    }

                    list.Add((
                        url!,
                        item.GetValue("status", StringComparison.OrdinalIgnoreCase)?.ToString() ?? "-",
                        item.GetValue("originalLength", StringComparison.OrdinalIgnoreCase)?.ToString() ?? "-"));
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                // 结构不认识就不列接口，正文照常导出
            }

            return list;
        }

        /// <summary>
        /// 转义行内 Markdown 特殊字符，避免标题里的 * 或 # 改变结构.
        /// </summary>
        /// <param name="value">原始文本.</param>
        /// <returns>转义后的单行文本.</returns>
        private static string EscapeInline(string value)
        {
            var single = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            foreach (var ch in new[] { '\\', '`', '*', '_', '[', ']', '<', '>', '#' })
            {
                single = single.Replace(ch.ToString(), "\\" + ch, StringComparison.Ordinal);
            }

            return single;
        }

        /// <summary>
        /// 转义表格单元格里的竖线，避免把列切开.
        /// </summary>
        /// <param name="value">单元格文本.</param>
        /// <returns>转义后的文本.</returns>
        private static string EscapeCell(string value)
        {
            return EscapeInline(value).Replace("|", "\\|", StringComparison.Ordinal);
        }
    }
}