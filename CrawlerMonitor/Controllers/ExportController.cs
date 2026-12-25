// <copyright file="ExportController.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Controllers
{
    using System;
    using System.IO;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerCore;
    using CrawlerFramework.CrawlerCore.Diagnostics;
    using CrawlerFramework.CrawlerCore.Export;
    using CrawlerFramework.CrawlerCore.Services;
    using CrawlerFramework.CrawlerMonitor.Services;
    using CrawlerFramework.CrawlerEntity.Models;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.AspNetCore.Mvc;

    /// <summary>
    /// 导出控制器.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class ExportController : ControllerBase
    {
        /// <summary>
        /// 导出URL控制器.
        /// </summary>
        private readonly CrawlerEngine crawlerEngine;

        /// <summary>
        /// 存储提供程序.
        /// </summary>
        private readonly IStorageProvider storageProvider;

        /// <summary>
        /// 数据导出服务.
        /// </summary>
        private readonly DataExportService exportService;

        /// <summary>
        /// 存储初始化状态（未注册时为 null，视为"已就绪"，保持旧行为）.
        /// </summary>
        private readonly StorageStartupState? storageStartup;

        /// <summary>
        /// 初始化 <see cref="ExportController"/> 类的新实例.
        /// </summary>
        /// <param name="crawlerEngine">爬虫引擎.</param>
        /// <param name="storageProvider">存储提供程序.</param>
        /// <param name="exportService">数据导出服务.</param>
        /// <param name="storageStartup">存储初始化状态.</param>
        public ExportController(CrawlerEngine crawlerEngine, IStorageProvider storageProvider, DataExportService exportService, StorageStartupState? storageStartup = null)
        {
            this.crawlerEngine = crawlerEngine ?? throw new ArgumentNullException(nameof(crawlerEngine), "爬虫引擎参数不能为空");
            this.storageProvider = storageProvider ?? throw new ArgumentNullException(nameof(storageProvider), "存储提供程序参数不能为空");
            this.exportService = exportService ?? throw new ArgumentNullException(nameof(exportService), "数据导出服务参数不能为空");
            this.storageStartup = storageStartup;
        }

        /// <summary>
        /// 导出URL.
        /// </summary>
        /// <param name="format">导出格式（json、csv、excel 或 md）.</param>
        /// <param name="domain">要导出的域名；留空表示导出最近的记录（不再报 500）.</param>
        /// <param name="limit">最多导出条数.</param>
        /// <returns>导出结果.</returns>
        [HttpPost("urls")]
        public async Task<IActionResult> ExportUrls(
            [FromQuery] string format = "json",
            [FromQuery] string? domain = null,
            [FromQuery] int limit = 1000)
        {
            string contentType;
            string extension;

            switch ((format ?? "json").ToLowerInvariant())
            {
                case "csv":
                    contentType = "text/csv";
                    extension = ".csv";
                    break;
                case "json":
                    contentType = "application/json";
                    extension = ".json";
                    break;
                case "excel":
                case "xlsx":
                    contentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                    extension = ".xlsx";
                    break;
                case "md":
                case "markdown":
                    // charset 必须带上：不然中文在浏览器里可能按 latin-1 解释
                    contentType = "text/markdown; charset=utf-8";
                    extension = ".md";
                    break;
                default:
                    return this.BadRequest(new { success = false, error = "不支持的导出格式，请使用 json、csv、excel 或 md" });
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "crawler-export-" + Guid.NewGuid().ToString("N"));

            try
            {
                // 导出同样要读存储：初始化窗口里别去排队等锁，直接答 503 + Retry-After
                var notReady = StorageGateResponse.Create(this, this.storageStartup);
                if (notReady != null)
                {
                    return notReady;
                }

                limit = Math.Clamp(limit, 1, 100000);

                // domain 为空就一直导出最近记录；以前这里是 500
                List<CrawlResult> urls;
                try
                {
                    urls = string.IsNullOrWhiteSpace(domain)
                        ? (await this.storageProvider.GetRecentAsync(0, limit)).ToList()
                        : (await this.storageProvider.GetByDomainAsync(domain, limit)).ToList();
                }
                catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
                {
                    // 只降级"读存储"这一步：后面写临时文件、序列化失败属于另一类问题，重试不会变好，仍走 500
                    return StorageGateResponse.FromReadFailure(this, null, ex, "Failed to export URLs");
                }

                var safeDomain = string.IsNullOrWhiteSpace(domain) ? "all" : SanitizeFileName(domain);
                var fileName = $"crawled_urls_{safeDomain}_{DateTime.UtcNow:yyyyMMddHHmmss}{extension}";

                Directory.CreateDirectory(tempDir);
                var tempFile = Path.Combine(tempDir, "export" + extension);

                await this.exportService.ExportAsync(urls, tempFile);
                var exportData = await System.IO.File.ReadAllBytesAsync(tempFile);

                return this.File(exportData, contentType, fileName);
            }
            catch (Exception ex)
            {
                return ErrorResponses.Fail(this, ex, includeSuccess: true);
            }
            finally
            {
                // 以前只删了 GetTempFileName 生成的空文件，.csv/.json/.xlsx 全留在临时目录
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch (IOException)
                {
                    // 清理失败不影响本次导出结果
                }
            }
        }

        private static string SanitizeFileName(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = value.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            return new string(chars);
        }

        /// <summary>
        /// 获取爬虫统计信息.
        /// </summary>
        /// <returns>爬虫统计信息.</returns>
        [HttpGet("statistics")]
        public async Task<IActionResult> GetStatistics()
        {
            try
            {
                var statistics = await this.crawlerEngine.GetStatisticsAsync();
                return this.Ok(statistics);
            }
            catch (Exception ex)
            {
                return ErrorResponses.Fail(this, ex);
            }
        }
    }
}
