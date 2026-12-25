// <copyright file="SQLiteStorage.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerStorage
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Data.SQLite;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerEntity.Enums;
    using CrawlerFramework.CrawlerEntity.Models;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// SQLite 存储实现.
    /// </summary>
    public class SQLiteStorage : IStorageProvider, IMetadataStore, IApiResponseIndex, IRawDataMaintenance, IDisposable
    {
        /// <summary>
        /// SQLite 存储实现.
        /// </summary>
        private readonly SQLiteConnection connection;

        /// <summary>
        /// 连接访问串行锁：SQLiteConnection 非线程安全，多 worker 并发写入时必须互斥.
        /// </summary>
        private readonly SemaphoreSlim dbLock = new(1, 1);

        /// <summary>
        /// 日志记录器.
        /// </summary>
        private readonly ILogger<SQLiteStorage> logger;

        /// <summary>
        /// 数据库路径.
        /// </summary>
        private readonly string databasePath;

        /// <summary>
        /// 是否已释放.
        /// </summary>
        private bool disposed = false;

        /// <summary>
        /// Initializes a new instance of the <see cref="SQLiteStorage"/> class.
        /// 构造函数.
        /// </summary>
        /// <param name="databasePath">数据库路径.</param>
        /// <param name="logger">日志记录器.</param>
        public SQLiteStorage(string? databasePath, ILogger<SQLiteStorage>? logger)
        {
            this.databasePath = databasePath ?? "crawler.db";
            this.logger = logger ?? NullLogger<SQLiteStorage>.Instance;
            this.connection = new SQLiteConnection($"Data Source={this.databasePath};Version=3;");
        }

        /// <summary>
        /// 初始化数据库.
        /// </summary>
        /// <remarks>
        /// 幂等：Monitor 启动时会初始化一次，引擎 <c>/start</c> 时还会再初始化一次，
        /// 而 <see cref="SQLiteConnection.OpenAsync"/> 对已打开的连接会抛
        /// "Operation is not valid due to the current state of the object"，导致 SQLite 后端根本起不来.
        /// </remarks>
        /// <returns>任务.</returns>
        public async Task InitializeAsync()
        {
            await this.dbLock.WaitAsync();
            try
            {
                if (this.connection.State == ConnectionState.Open)
                {
                    return;
                }

                await this.connection.OpenAsync();
                await this.CreateTablesAsync();
                await this.EnsureCrawlResultColumnsAsync();
                this.logger.LogInformation("SQLite storage initialized with database: {DatabasePath}", this.databasePath);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to initialize SQLite storage");
                throw;
            }
            finally
            {
                this.dbLock.Release();
            }
        }

        /// <summary>
        /// 异步保存爬取结果.
        /// </summary>
        /// <param name="result">爬取结果.</param>
        /// <returns>任务.</returns>
        public async Task SaveAsync(CrawlResult result)
        {
            await this.BatchSaveAsync([result]);
        }

        /// <summary>
        /// 异步批量保存爬取结果.
        /// </summary>
        /// <param name="results">爬取结果列表.</param>
        /// <returns>任务.</returns>
        public async Task BatchSaveAsync(List<CrawlResult> results)
        {
            if (results == null || results.Count == 0)
            {
                return;
            }

            // SQLiteConnection 非线程安全：同一连接上的写入必须串行，避免多 worker 并发时 "database is locked"
            await this.dbLock.WaitAsync();
            try
            {
                using var transaction = this.connection.BeginTransaction();

                try
                {
                // 批量插入CrawlResults
                var crawlResultsCommand = new SQLiteCommand(
                    @"INSERT OR REPLACE INTO CrawlResults 
                      (Url, Content, RawData, ContentType, StatusCode, DownloadTimeMs, ProcessedAt, Depth, Referrer, Title, TextContent, ErrorMessage, IsSuccess, ContentFile, ContentSha256, ContentLength, IsTruncated, FinalUrl)
                      VALUES (@Url, @Content, @RawData, @ContentType, @StatusCode, @DownloadTimeMs, @ProcessedAt, @Depth, @Referrer, @Title, @TextContent, @ErrorMessage, @IsSuccess, @ContentFile, @ContentSha256, @ContentLength, @IsTruncated, @FinalUrl)",
                    this.connection,
                    transaction);

                // 批量插入ExtractedData
                var extractedDataCommand = new SQLiteCommand(
                    @"INSERT INTO ExtractedData (Url, DataKey, DataValue, DataType)
                      VALUES (@Url, @Key, @Value, @Type)",
                    this.connection,
                    transaction);

                // 批量插入Links
                var linksCommand = new SQLiteCommand(
                    @"INSERT OR IGNORE INTO Links (SourceUrl, TargetUrl)
                      VALUES (@SourceUrl, @TargetUrl)",
                    this.connection,
                    transaction);

                // 批量插入Images
                var imagesCommand = new SQLiteCommand(
                    @"INSERT INTO Images (Url, ImageUrl)
                      VALUES (@Url, @ImageUrl)",
                    this.connection,
                    transaction);

                // 批量插入UrlStates
                var urlStatesCommand = new SQLiteCommand(
                    @"INSERT OR REPLACE INTO UrlStates 
                      (Url, DiscoveredAt, ProcessedAt, StatusCode, ContentLength, ContentType, DownloadTimeMs, ErrorMessage, RetryCount)
                      VALUES (@Url, @DiscoveredAt, @ProcessedAt, @StatusCode, @ContentLength, @ContentType, @DownloadTimeMs, @ErrorMessage, @RetryCount)",
                    this.connection,
                    transaction);

                // 准备参数：SQL Server 式占位符必须显式声明，否则参数集合为空，索引器取值直接抛 ArgumentOutOfRange
                crawlResultsCommand.Parameters.Add("@Url", DbType.String);
                crawlResultsCommand.Parameters.Add("@Content", DbType.String);
                crawlResultsCommand.Parameters.Add("@RawData", DbType.Binary);
                crawlResultsCommand.Parameters.Add("@ContentType", DbType.String);
                crawlResultsCommand.Parameters.Add("@StatusCode", DbType.Int32);
                crawlResultsCommand.Parameters.Add("@DownloadTimeMs", DbType.Int64);
                crawlResultsCommand.Parameters.Add("@ProcessedAt", DbType.DateTime);
                crawlResultsCommand.Parameters.Add("@Depth", DbType.Int32);
                crawlResultsCommand.Parameters.Add("@Referrer", DbType.String);
                crawlResultsCommand.Parameters.Add("@Title", DbType.String);
                crawlResultsCommand.Parameters.Add("@TextContent", DbType.String);
                crawlResultsCommand.Parameters.Add("@ErrorMessage", DbType.String);
                crawlResultsCommand.Parameters.Add("@IsSuccess", DbType.Int32);
                crawlResultsCommand.Parameters.Add("@ContentFile", DbType.String);
                crawlResultsCommand.Parameters.Add("@ContentSha256", DbType.String);
                crawlResultsCommand.Parameters.Add("@ContentLength", DbType.Int64);
                crawlResultsCommand.Parameters.Add("@IsTruncated", DbType.Int32);
                crawlResultsCommand.Parameters.Add("@FinalUrl", DbType.String);

                extractedDataCommand.Parameters.Add("@Url", DbType.String);
                extractedDataCommand.Parameters.Add("@Key", DbType.String);
                extractedDataCommand.Parameters.Add("@Value", DbType.String);
                extractedDataCommand.Parameters.Add("@Type", DbType.String);

                linksCommand.Parameters.Add("@SourceUrl", DbType.String);
                linksCommand.Parameters.Add("@TargetUrl", DbType.String);

                imagesCommand.Parameters.Add("@Url", DbType.String);
                imagesCommand.Parameters.Add("@ImageUrl", DbType.String);

                urlStatesCommand.Parameters.Add("@Url", DbType.String);
                urlStatesCommand.Parameters.Add("@DiscoveredAt", DbType.DateTime);
                urlStatesCommand.Parameters.Add("@ProcessedAt", DbType.DateTime);
                urlStatesCommand.Parameters.Add("@StatusCode", DbType.Int32);
                urlStatesCommand.Parameters.Add("@ContentLength", DbType.Int64);
                urlStatesCommand.Parameters.Add("@ContentType", DbType.String);
                urlStatesCommand.Parameters.Add("@DownloadTimeMs", DbType.Double);
                urlStatesCommand.Parameters.Add("@ErrorMessage", DbType.String);
                urlStatesCommand.Parameters.Add("@RetryCount", DbType.Int32);

                // 准备参数
                var crawlResultsParams = new SQLiteParameterCollectionWrapper(crawlResultsCommand.Parameters);
                var extractedDataParams = new SQLiteParameterCollectionWrapper(extractedDataCommand.Parameters);
                var linksParams = new SQLiteParameterCollectionWrapper(linksCommand.Parameters);
                var imagesParams = new SQLiteParameterCollectionWrapper(imagesCommand.Parameters);
                var urlStatesParams = new SQLiteParameterCollectionWrapper(urlStatesCommand.Parameters);

                // 子表清理命令在循环外只建一次：原来每条结果都 new 三个 SQLiteCommand
                var deleteExtractedDataCommand = new SQLiteCommand("DELETE FROM ExtractedData WHERE Url = @Url", this.connection, transaction);
                deleteExtractedDataCommand.Parameters.Add("@Url", DbType.String);
                var deleteLinksCommand = new SQLiteCommand("DELETE FROM Links WHERE SourceUrl = @SourceUrl", this.connection, transaction);
                deleteLinksCommand.Parameters.Add("@SourceUrl", DbType.String);
                var deleteImagesCommand = new SQLiteCommand("DELETE FROM Images WHERE Url = @Url", this.connection, transaction);
                deleteImagesCommand.Parameters.Add("@Url", DbType.String);

                // 接口索引：同页重爬时先清旧行，再按本次捕获重写
                var deleteApiIndexCommand = new SQLiteCommand("DELETE FROM ApiResponseIndex WHERE PageUrl = @PageUrl", this.connection, transaction);
                deleteApiIndexCommand.Parameters.Add("@PageUrl", DbType.String);
                var apiIndexCommand = new SQLiteCommand(
                    @"INSERT OR REPLACE INTO ApiResponseIndex
                      (PageUrl, ApiUrl, PageHost, StatusCode, ContentType, OriginalLength, IsTruncated, BodySnippet, CapturedAt)
                      VALUES (@PageUrl, @ApiUrl, @PageHost, @StatusCode, @ContentType, @OriginalLength, @IsTruncated, @BodySnippet, @CapturedAt)",
                    this.connection,
                    transaction);
                apiIndexCommand.Parameters.Add("@PageUrl", DbType.String);
                apiIndexCommand.Parameters.Add("@ApiUrl", DbType.String);
                apiIndexCommand.Parameters.Add("@PageHost", DbType.String);
                apiIndexCommand.Parameters.Add("@StatusCode", DbType.Int32);
                apiIndexCommand.Parameters.Add("@ContentType", DbType.String);
                apiIndexCommand.Parameters.Add("@OriginalLength", DbType.Int32);
                apiIndexCommand.Parameters.Add("@IsTruncated", DbType.Int32);
                apiIndexCommand.Parameters.Add("@BodySnippet", DbType.String);
                apiIndexCommand.Parameters.Add("@CapturedAt", DbType.DateTime);

                foreach (var result in results)
                {
                    // 插入CrawlResults
                    crawlResultsParams["@Url"].Value = result.Request.Url;
                    crawlResultsParams["@Content"].Value = result.DownloadResult.Content;
                    crawlResultsParams["@RawData"].Value = result.DownloadResult.RawData is { Length: > 0 } raw ? raw : DBNull.Value;
                    crawlResultsParams["@ContentType"].Value = result.DownloadResult.ContentType;
                    crawlResultsParams["@StatusCode"].Value = result.DownloadResult.StatusCode;
                    crawlResultsParams["@DownloadTimeMs"].Value = result.DownloadResult.DownloadTimeMs;
                crawlResultsParams["@ProcessedAt"].Value = result.ProcessedAt == default ? DateTime.UtcNow : result.ProcessedAt;
                    crawlResultsParams["@Depth"].Value = result.Request.Depth;
                    crawlResultsParams["@Referrer"].Value = result.Request.Referrer ?? (object)DBNull.Value;
                    crawlResultsParams["@Title"].Value = result.ParseResult?.Title ?? (object)DBNull.Value;
                    crawlResultsParams["@TextContent"].Value = result.ParseResult?.TextContent ?? (object)DBNull.Value;
                    crawlResultsParams["@ErrorMessage"].Value = result.DownloadResult.ErrorMessage ?? (object)DBNull.Value;
                    crawlResultsParams["@IsSuccess"].Value = result.DownloadResult.IsSuccess ? 1 : 0;
                    crawlResultsParams["@ContentFile"].Value = string.IsNullOrEmpty(result.DownloadResult.ContentFile) ? DBNull.Value : result.DownloadResult.ContentFile;
                    crawlResultsParams["@ContentSha256"].Value = string.IsNullOrEmpty(result.DownloadResult.ContentSha256) ? DBNull.Value : result.DownloadResult.ContentSha256;
                    crawlResultsParams["@ContentLength"].Value = result.DownloadResult.ContentLength;
                    crawlResultsParams["@IsTruncated"].Value = result.DownloadResult.IsTruncated ? 1 : 0;
                    crawlResultsParams["@FinalUrl"].Value = string.IsNullOrEmpty(result.DownloadResult.FinalUrl) ? DBNull.Value : result.DownloadResult.FinalUrl;
                    await crawlResultsCommand.ExecuteNonQueryAsync();

                    // 插入ExtractedData
                    if (result.ParseResult?.ExtractedData != null)
                    {
                        // 先删除旧数据
                        deleteExtractedDataCommand.Parameters["@Url"].Value = result.Request.Url;
                        await deleteExtractedDataCommand.ExecuteNonQueryAsync();

                        foreach (var data in result.ParseResult.ExtractedData)
                        {
                            extractedDataParams["@Url"].Value = result.Request.Url;
                            extractedDataParams["@Key"].Value = data.Key;
                            extractedDataParams["@Value"].Value = SerializeExtractedValue(data.Value);
                            extractedDataParams["@Type"].Value = data.Value?.GetType().Name ?? "String";
                            await extractedDataCommand.ExecuteNonQueryAsync();
                        }
                    }

                    // 插入Links
                    if (result.ParseResult?.Links != null)
                    {
                        // 先删除旧数据
                        deleteLinksCommand.Parameters["@SourceUrl"].Value = result.Request.Url;
                        await deleteLinksCommand.ExecuteNonQueryAsync();

                        foreach (var link in result.ParseResult.Links)
                        {
                            linksParams["@SourceUrl"].Value = result.Request.Url;
                            linksParams["@TargetUrl"].Value = link;
                            await linksCommand.ExecuteNonQueryAsync();
                        }
                    }

                    // 插入Images
                    if (result.ParseResult?.Images != null)
                    {
                        // 先删除旧数据
                        deleteImagesCommand.Parameters["@Url"].Value = result.Request.Url;
                        await deleteImagesCommand.ExecuteNonQueryAsync();

                        foreach (var imageUrl in result.ParseResult.Images)
                        {
                            imagesParams["@Url"].Value = result.Request.Url;
                            imagesParams["@ImageUrl"].Value = imageUrl;
                            await imagesCommand.ExecuteNonQueryAsync();
                        }
                    }

                    // 插入接口索引
                    deleteApiIndexCommand.Parameters["@PageUrl"].Value = result.Request.Url;
                    await deleteApiIndexCommand.ExecuteNonQueryAsync();

                    var capturedAt = result.ProcessedAt == default ? DateTime.UtcNow : result.ProcessedAt;
                    foreach (var captured in ApiResponseIndexFactory.Extract(result))
                    {
                        var entry = ApiResponseIndexFactory.CreateEntry(result.Request.Url, captured, capturedAt);
                        apiIndexCommand.Parameters["@PageUrl"].Value = entry.PageUrl;
                        apiIndexCommand.Parameters["@ApiUrl"].Value = entry.ApiUrl;
                        apiIndexCommand.Parameters["@PageHost"].Value = ApiResponseIndexFactory.GetPageHost(entry.PageUrl);
                        apiIndexCommand.Parameters["@StatusCode"].Value = entry.StatusCode;
                        apiIndexCommand.Parameters["@ContentType"].Value = entry.ContentType;
                        apiIndexCommand.Parameters["@OriginalLength"].Value = entry.OriginalLength;
                        apiIndexCommand.Parameters["@IsTruncated"].Value = entry.IsTruncated ? 1 : 0;
                        apiIndexCommand.Parameters["@BodySnippet"].Value = entry.BodySnippet;
                        apiIndexCommand.Parameters["@CapturedAt"].Value = entry.CapturedAt.ToUniversalTime();
                        await apiIndexCommand.ExecuteNonQueryAsync();
                    }

                    // 插入UrlStates
                    var urlState = new UrlState
                    {
                        Url = result.Request.Url,
                        DiscoveredAt = result.Request.QueuedAt ?? result.ProcessedAt, // 记录真实入队时间，缺失时退化为处理时间
                        ProcessedAt = result.ProcessedAt,
                        StatusCode = result.DownloadResult.StatusCode,
                        ContentLength = result.DownloadResult.ContentLength,
                        ContentType = result.DownloadResult.ContentType,
                        DownloadTime = TimeSpan.FromMilliseconds(result.DownloadResult.DownloadTimeMs),
                        ErrorMessage = result.DownloadResult.ErrorMessage ?? string.Empty,
                    };

                    urlStatesParams["@Url"].Value = urlState.Url;
                    urlStatesParams["@DiscoveredAt"].Value = urlState.DiscoveredAt;
                    urlStatesParams["@ProcessedAt"].Value = urlState.ProcessedAt ?? (object)DBNull.Value;
                    urlStatesParams["@StatusCode"].Value = urlState.StatusCode;
                    urlStatesParams["@ContentLength"].Value = urlState.ContentLength;
                    urlStatesParams["@ContentType"].Value = urlState.ContentType ?? (object)DBNull.Value;
                    urlStatesParams["@DownloadTimeMs"].Value = urlState.DownloadTime.TotalMilliseconds;
                    urlStatesParams["@ErrorMessage"].Value = urlState.ErrorMessage ?? (object)DBNull.Value;
                    urlStatesParams["@RetryCount"].Value = urlState.RetryCount;
                    await urlStatesCommand.ExecuteNonQueryAsync();
                }

                transaction.Commit();
                this.logger.LogDebug("Batch saved {Count} crawl results to SQLite", results.Count);
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    this.logger.LogError(ex, "Failed to batch save crawl results");
                    throw;
                }
            }
            finally
            {
                this.dbLock.Release();
            }
        }

        /// <summary>
        /// 按关键字检索已捕获的接口记录.
        /// </summary>
        /// <param name="query">关键字，匹配接口地址、页面地址与响应体摘要.</param>
        /// <param name="pageHost">限定页面所属域名.</param>
        /// <param name="limit">返回条数上限.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>按抓取时间倒序的索引条目.</returns>
        public async Task<IReadOnlyList<ApiResponseIndexEntry>> SearchApiResponsesAsync(
            string? query,
            string? pageHost,
            int limit,
            CancellationToken cancellationToken = default)
        {
            var take = Math.Clamp(limit <= 0 ? 50 : limit, 1, 500);
            var keyword = query?.Trim();
            var host = pageHost?.Trim();

            var sql = new StringBuilder(
                "SELECT PageUrl, ApiUrl, StatusCode, ContentType, OriginalLength, IsTruncated, BodySnippet, CapturedAt FROM ApiResponseIndex WHERE 1 = 1");

            if (!string.IsNullOrEmpty(keyword))
            {
                sql.Append(" AND (ApiUrl LIKE @Like ESCAPE '\\' OR PageUrl LIKE @Like ESCAPE '\\' OR BodySnippet LIKE @Like ESCAPE '\\')");
            }

            if (!string.IsNullOrEmpty(host))
            {
                sql.Append(" AND PageHost = @Host COLLATE NOCASE");
            }

            sql.Append(" ORDER BY CapturedAt DESC, ApiUrl ASC LIMIT @Limit");

            var results = new List<ApiResponseIndexEntry>();

            await this.dbLock.WaitAsync(cancellationToken);
            try
            {
                using var command = new SQLiteCommand(sql.ToString(), this.connection);
                if (!string.IsNullOrEmpty(keyword))
                {
                    command.Parameters.AddWithValue("@Like", "%" + EscapeLike(keyword) + "%");
                }

                if (!string.IsNullOrEmpty(host))
                {
                    command.Parameters.AddWithValue("@Host", host);
                }

                command.Parameters.AddWithValue("@Limit", take);

                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    results.Add(ReadApiIndexEntry(reader));
                }
            }
            finally
            {
                this.dbLock.Release();
            }

            return results;
        }

        /// <summary>
        /// 用数据库里已存的 apiResponses 重建接口索引.
        /// </summary>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>重建后的条目数.</returns>
        public async Task<int> RebuildApiIndexAsync(CancellationToken cancellationToken = default)
        {
            return await this.RebuildApiIndexAsync(null, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<int> RebuildApiIndexAsync(ApiIndexPruneOptions? retention, CancellationToken cancellationToken = default)
        {
            var rows = new List<(string PageUrl, string DataValue, DateTime CapturedAt)>();

            await this.dbLock.WaitAsync(cancellationToken);
            try
            {
                using var readCommand = new SQLiteCommand(
                    @"SELECT e.Url, e.DataValue, r.ProcessedAt
                      FROM ExtractedData e
                      JOIN CrawlResults r ON r.Url = e.Url
                      WHERE e.DataKey = 'apiResponses'",
                    this.connection);

                using var reader = await readCommand.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (reader.IsDBNull(1))
                    {
                        continue;
                    }

                    var pageUrl = reader.GetString(0);
                    var payload = reader.GetString(1);
                    var capturedAt = reader.IsDBNull(2) ? DateTime.UtcNow : DateTime.SpecifyKind(Convert.ToDateTime(reader.GetValue(2), CultureInfo.InvariantCulture), DateTimeKind.Utc);
                    rows.Add((pageUrl, payload, capturedAt));
                }
            }
            finally
            {
                this.dbLock.Release();
            }

            var entries = new Dictionary<string, ApiResponseIndexEntry>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();

                JArray? array;
                try
                {
                    array = JArray.Parse(row.DataValue);
                }
                catch (JsonException)
                {
                    // 旧库里复杂值只存了类型名（形如 System.Collections...），这类行跳过即可
                    continue;
                }

                foreach (var entry in ApiResponseIndexFactory.CreateEntries(row.PageUrl, row.CapturedAt, array))
                {
                    entries[entry.PageUrl + "\u001f" + entry.ApiUrl] = entry;
                }
            }

            var kept = ApiIndexRetentionFilter.Apply(entries.Values, retention);

            if (retention?.DryRun == true)
            {
                this.logger.LogInformation(
                    "API response index rebuild dry run in SQLite: {Kept} of {Total} entries would be written",
                    kept.Count,
                    entries.Count);
                return kept.Count;
            }

            await this.dbLock.WaitAsync(cancellationToken);
            try
            {
                using var transaction = this.connection.BeginTransaction();
                using var deleteCommand = new SQLiteCommand("DELETE FROM ApiResponseIndex", this.connection, transaction);
                await deleteCommand.ExecuteNonQueryAsync(cancellationToken);

                using var insertCommand = new SQLiteCommand(
                    @"INSERT OR REPLACE INTO ApiResponseIndex
                      (PageUrl, ApiUrl, PageHost, StatusCode, ContentType, OriginalLength, IsTruncated, BodySnippet, CapturedAt)
                      VALUES (@PageUrl, @ApiUrl, @PageHost, @StatusCode, @ContentType, @OriginalLength, @IsTruncated, @BodySnippet, @CapturedAt)",
                    this.connection,
                    transaction);
                insertCommand.Parameters.Add("@PageUrl", DbType.String);
                insertCommand.Parameters.Add("@ApiUrl", DbType.String);
                insertCommand.Parameters.Add("@PageHost", DbType.String);
                insertCommand.Parameters.Add("@StatusCode", DbType.Int32);
                insertCommand.Parameters.Add("@ContentType", DbType.String);
                insertCommand.Parameters.Add("@OriginalLength", DbType.Int32);
                insertCommand.Parameters.Add("@IsTruncated", DbType.Int32);
                insertCommand.Parameters.Add("@BodySnippet", DbType.String);
                insertCommand.Parameters.Add("@CapturedAt", DbType.DateTime);

                foreach (var entry in kept)
                {
                    insertCommand.Parameters["@PageUrl"].Value = entry.PageUrl;
                    insertCommand.Parameters["@ApiUrl"].Value = entry.ApiUrl;
                    insertCommand.Parameters["@PageHost"].Value = ApiResponseIndexFactory.GetPageHost(entry.PageUrl);
                    insertCommand.Parameters["@StatusCode"].Value = entry.StatusCode;
                    insertCommand.Parameters["@ContentType"].Value = entry.ContentType;
                    insertCommand.Parameters["@OriginalLength"].Value = entry.OriginalLength;
                    insertCommand.Parameters["@IsTruncated"].Value = entry.IsTruncated ? 1 : 0;
                    insertCommand.Parameters["@BodySnippet"].Value = entry.BodySnippet;
                    insertCommand.Parameters["@CapturedAt"].Value = entry.CapturedAt.ToUniversalTime();
                    await insertCommand.ExecuteNonQueryAsync(cancellationToken);
                }

                transaction.Commit();
            }
            finally
            {
                this.dbLock.Release();
            }

            this.logger.LogInformation(
                "API response index rebuilt in SQLite: {Count} of {Total} entries",
                kept.Count,
                entries.Count);
            return kept.Count;
        }

        /// <summary>
        /// 按保留期与条数上限裁剪索引.
        /// </summary>
        /// <param name="options">清理参数.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>删除（dryRun 时为预计删除）的条目数.</returns>
        public async Task<int> PruneApiIndexAsync(ApiIndexPruneOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);

            var cutoff = (options.CutoffUtc.Kind == DateTimeKind.Utc ? options.CutoffUtc : options.CutoffUtc.ToUniversalTime()).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var max = options.MaxEntries;

            await this.dbLock.WaitAsync(cancellationToken);
            try
            {
                if (options.DryRun)
                {
                    var expired = await CountAsync(
                        "SELECT COUNT(*) FROM ApiResponseIndex WHERE CapturedAt IS NULL OR CapturedAt < @p0",
                        cutoff).ConfigureAwait(false);

                    var beyondMax = max > 0
                        ? await CountAsync(
                            @"SELECT COUNT(*) FROM (
                                  SELECT 1 FROM ApiResponseIndex
                                  WHERE CapturedAt >= @p0
                                  ORDER BY CapturedAt DESC
                                  LIMIT -1 OFFSET @p1
                              )",
                            cutoff,
                            max).ConfigureAwait(false)
                        : 0;

                    return expired + beyondMax;
                }

                using var transaction = this.connection.BeginTransaction();
                try
                {
                    using var deleteExpired = new SQLiteCommand(
                        "DELETE FROM ApiResponseIndex WHERE CapturedAt IS NULL OR CapturedAt < @Cutoff",
                        this.connection,
                        transaction);
                    deleteExpired.Parameters.AddWithValue("@Cutoff", cutoff);
                    var removed = await deleteExpired.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                    if (max > 0)
                    {
                        // 先按时间淘汰，再对剩余部分留最新 N 条：两个条件叠加时以"时间优先"为准
                        using var deleteBeyondMax = new SQLiteCommand(
                            @"DELETE FROM ApiResponseIndex WHERE rowid IN (
                                  SELECT rowid FROM ApiResponseIndex
                                  ORDER BY CapturedAt DESC
                                  LIMIT -1 OFFSET @Max
                              )",
                            this.connection,
                            transaction);
                        deleteBeyondMax.Parameters.AddWithValue("@Max", max);
                        removed += await deleteBeyondMax.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    transaction.Commit();

                    if (removed > 0)
                    {
                        this.logger.LogInformation(
                            "API response index pruned in SQLite: removed {Removed} (cutoff {Cutoff}, max {Max})",
                            removed,
                            cutoff,
                            max);
                    }

                    return removed;
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
            finally
            {
                this.dbLock.Release();
            }
        }

        /// <summary>
        /// 清理历史原始字节：把 <c>CrawlResults.RawData</c> 置 NULL，正文与内容块引用不动.
        /// </summary>
        /// <remarks>
        /// <para>先数后改，两步都在同一把 <c>dbLock</c> 里：SQLite 单连接非线程安全，
        /// 边数边被别的写入插队会让"预计释放"和"实际清掉"对不上.</para>
        /// <para>UPDATE 里用子查询带 LIMIT 取最旧的 N 条，避免一次锁住整表跑几十万行；
        /// SQLite 的 <c>LIMIT -1</c> 表示不限.</para>
        /// </remarks>
        /// <param name="options">清理参数.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>清理统计.</returns>
        public async Task<RawDataCleanupResult> ClearRawDataAsync(RawDataCleanupOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);

            var stopwatch = Stopwatch.StartNew();
            var result = new RawDataCleanupResult { DryRun = options.DryRun };
            var cutoff = options.CutoffUtc?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            // SQLite 的 LIMIT -1 表示不限，直接写成字面量，省得把 -1 当参数绑进去
            var limitSql = options.MaxRecords > 0 ? "@Limit" : "-1";

            await this.dbLock.WaitAsync(cancellationToken);
            try
            {
                using (var eligibleCommand = new SQLiteCommand(
                    @"SELECT COUNT(*) FROM CrawlResults
                      WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)",
                    this.connection))
                {
                    eligibleCommand.Parameters.AddWithValue("@Cutoff", (object?)cutoff ?? DBNull.Value);
                    result.Eligible = Convert.ToInt64(await eligibleCommand.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
                }

                // 只统计本次会处理的那一段（最旧的 N 条），字节数才算得准
                using (var selectedCommand = new SQLiteCommand(
                    @"SELECT COUNT(*), COALESCE(SUM(L), 0) FROM (
                          SELECT LENGTH(RawData) AS L FROM CrawlResults
                          WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)
                          ORDER BY ProcessedAt ASC
                          LIMIT " + limitSql + @"
                      )",
                    this.connection))
                {
                    selectedCommand.Parameters.AddWithValue("@Cutoff", (object?)cutoff ?? DBNull.Value);
                    if (options.MaxRecords > 0)
                    {
                        selectedCommand.Parameters.AddWithValue("@Limit", options.MaxRecords);
                    }
                    using var reader = await selectedCommand.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        result.Selected = reader.GetInt64(0);
                        result.EstimatedBytesFreed = reader.GetInt64(1);
                    }
                }

                // 口径与文件后端一致：全部记录数，不加 RawData 条件（否则与 Eligible 的差值恒为 0）
                result.Scanned = await this.CountAsync("SELECT COUNT(*) FROM CrawlResults").ConfigureAwait(false);

                // 明细：与 update 完全相同的筛选与排序，只多一个 LIMIT；dry-run 也照查，用来先看"会动到哪些"
                result.AffectedUrls = await this.LoadAffectedUrlsAsync(cutoff, options.MaxRecords, cancellationToken).ConfigureAwait(false);

                if (options.DryRun || result.Selected == 0)
                {
                    return result;
                }

                using var transaction = this.connection.BeginTransaction();
                try
                {
                    using var updateCommand = new SQLiteCommand(
                        @"UPDATE CrawlResults SET RawData = NULL
                          WHERE Url IN (
                              SELECT Url FROM CrawlResults
                              WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)
                              ORDER BY ProcessedAt ASC
                              LIMIT " + limitSql + @"
                          )",
                        this.connection,
                        transaction);
                    updateCommand.Parameters.AddWithValue("@Cutoff", (object?)cutoff ?? DBNull.Value);
                    if (options.MaxRecords > 0)
                    {
                        updateCommand.Parameters.AddWithValue("@Limit", options.MaxRecords);
                    }
                    result.Cleared = await updateCommand.ExecuteNonQueryAsync(cancellationToken);
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }

                return result;
            }
            finally
            {
                stopwatch.Stop();
                result.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;

                // 放在 finally：dry-run 与正常路径都会经过这里，一处算完不留两条分支
                result.Remaining = Math.Max(0, result.Eligible - result.Cleared);
                this.dbLock.Release();

                this.logger.LogInformation(
                    "Raw data cleanup in SQLite: eligible {Eligible}, selected {Selected}, cleared {Cleared}, remaining {Remaining}, ~{Bytes} bytes, dryRun={DryRun}",
                    result.Eligible,
                    result.Selected,
                    result.Cleared,
                    result.Remaining,
                    result.EstimatedBytesFreed,
                    result.DryRun);
            }
        }

        /// <summary>
        /// 取本次会被清理的记录地址明细（最多 <see cref="RawDataCleanupResult.MaxAffectedUrls"/> 条）.
        /// </summary>
        /// <param name="cutoff">时间上限（已格式化的 UTC 字符串）.</param>
        /// <param name="maxRecords">条数上限；小于等于 0 表示不限.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>地址明细.</returns>
        private async Task<IReadOnlyList<string>> LoadAffectedUrlsAsync(
            string? cutoff,
            int maxRecords,
            CancellationToken cancellationToken)
        {
            using var command = new SQLiteCommand(
                @"SELECT Url FROM CrawlResults
                  WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)
                  ORDER BY ProcessedAt ASC
                  LIMIT @DetailLimit",
                this.connection);
            command.Parameters.AddWithValue("@Cutoff", (object?)cutoff ?? DBNull.Value);
            command.Parameters.AddWithValue("@DetailLimit", Math.Min(maxRecords > 0 ? maxRecords : RawDataCleanupResult.MaxAffectedUrls, RawDataCleanupResult.MaxAffectedUrls));

            var urls = new List<string>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                urls.Add(reader.GetString(0));
            }

            return urls;
        }

        /// <summary>
        /// 执行一个计数查询（参数按 @p0、@p1... 顺序绑定）.
        /// </summary>
        /// <param name="sql">SQL.</param>
        /// <param name="args">参数.</param>
        /// <returns>计数值.</returns>
        private async Task<int> CountAsync(string sql, params object[] args)
        {
            using var command = new SQLiteCommand(sql, this.connection);
            for (var i = 0; i < args.Length; i++)
            {
                command.Parameters.AddWithValue("@p" + i.ToString(CultureInfo.InvariantCulture), args[i]);
            }

            var value = await command.ExecuteScalarAsync().ConfigureAwait(false);
            return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 把提取值转成可入库的文本：标量按原样，复杂对象存 JSON.
        /// </summary>
        /// <param name="value">提取值.</param>
        /// <returns>入库文本.</returns>
        private static string SerializeExtractedValue(object? value)
        {
            return ExtractedValueSerializer.Serialize(value);
        }

        /// <summary>
        /// 转义 LIKE 通配符，避免用户输入里的 % 和 _ 被当成模式.
        /// </summary>
        /// <param name="value">原始关键字.</param>
        /// <returns>转义后的关键字.</returns>
        private static string EscapeLike(string value)
        {
            return value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
        }

        /// <summary>
        /// 从结果行读取索引条目.
        /// </summary>
        /// <param name="reader">数据读取器.</param>
        /// <returns>索引条目.</returns>
        private static ApiResponseIndexEntry ReadApiIndexEntry(IDataRecord reader)
        {
            return new ApiResponseIndexEntry
            {
                PageUrl = reader.GetString(0),
                ApiUrl = reader.GetString(1),
                StatusCode = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                ContentType = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                OriginalLength = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                IsTruncated = !reader.IsDBNull(5) && reader.GetInt32(5) != 0,
                BodySnippet = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                CapturedAt = reader.IsDBNull(7) ? DateTime.MinValue : DateTime.SpecifyKind(Convert.ToDateTime(reader.GetValue(7), CultureInfo.InvariantCulture), DateTimeKind.Utc),
            };
        }

        /// <summary>
        /// 异步根据域名获取爬取结果.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="limit">限制数量.</param>
        /// <returns>爬取结果列表.</returns>
        public async Task<IEnumerable<CrawlResult>> GetByDomainAsync(string domain, int limit = 100)
        {
            var results = new List<CrawlResult>();

            var command = new SQLiteCommand(
                @"SELECT * FROM CrawlResults 
                  WHERE Url LIKE @Domain 
                  ORDER BY ProcessedAt DESC 
                  LIMIT @Limit",
                this.connection);

            command.Parameters.AddWithValue("@Domain", $"%{domain}%");
            command.Parameters.AddWithValue("@Limit", limit);

            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var result = await this.ReadCrawlResultAsync((SQLiteDataReader)reader);
                if (result != null)
                {
                    results.Add(result);
                }
            }

            return results;
        }

        /// <summary>
        /// 异步根据URL获取爬取结果.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>爬取结果.</returns>
        public async Task<CrawlResult?> GetByUrlAsync(string url)
        {
            var command = new SQLiteCommand(
                "SELECT * FROM CrawlResults WHERE Url = @Url",
                this.connection);

            command.Parameters.AddWithValue("@Url", url);

            using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return await this.ReadCrawlResultAsync((SQLiteDataReader)reader);
            }

            return null;
        }

        /// <summary>
        /// 异步获取总记录数.
        /// </summary>
        /// <returns>总记录数.</returns>
        public async Task<long> GetTotalCountAsync()
        {
            var command = new SQLiteCommand("SELECT COUNT(*) FROM CrawlResults", this.connection);
            var result = await command.ExecuteScalarAsync();
            return Convert.ToInt64(result);
        }

        /// <summary>
        /// 异步根据URL删除爬取结果.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>是否删除成功.</returns>
        public async Task<bool> DeleteAsync(string url)
        {
            using var transaction = this.connection.BeginTransaction();

            try
            {
                // 删除相关数据（由于外键约束，应该自动级联删除）
                var deleteCommands = new[]
                {
                    "DELETE FROM CrawlResults WHERE Url = @Url",
                    "DELETE FROM UrlStates WHERE Url = @Url",
                };

                foreach (var deleteCommand in deleteCommands)
                {
                    using var command = new SQLiteCommand(deleteCommand, this.connection, transaction);
                    command.Parameters.AddWithValue("@Url", url);
                    await command.ExecuteNonQueryAsync();
                }

                transaction.Commit();
                this.logger.LogInformation("Deleted data for URL: {Url}", url);
                return true;
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                this.logger.LogError(ex, "Failed to delete data for {Url}", url);
                return false;
            }
        }

        /// <summary>
        /// 异步保存爬取状态.
        /// </summary>
        /// <param name="state">爬取状态.</param>
        /// <returns>任务.</returns>
        public async Task SaveCrawlStateAsync(CrawlState state)
        {
            var command = new SQLiteCommand(
                @"INSERT OR REPLACE INTO CrawlStates 
                  (JobId, StartTime, EndTime, TotalUrlsDiscovered, TotalUrlsProcessed, TotalErrors, Statistics, Status, Configuration)
                  VALUES (@JobId, @StartTime, @EndTime, @TotalUrlsDiscovered, @TotalUrlsProcessed, @TotalErrors, @Statistics, @Status, @Configuration)",
                this.connection);

            command.Parameters.AddWithValue("@JobId", state.JobId);
            command.Parameters.AddWithValue("@StartTime", state.StartTime);
            command.Parameters.AddWithValue("@EndTime", state.EndTime ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@TotalUrlsDiscovered", state.TotalUrlsDiscovered);
            command.Parameters.AddWithValue("@TotalUrlsProcessed", state.TotalUrlsProcessed);
            command.Parameters.AddWithValue("@TotalErrors", state.TotalErrors);
            command.Parameters.AddWithValue(
                "@Statistics",
                JsonConvert.SerializeObject(state.Statistics, Formatting.Indented));
            command.Parameters.AddWithValue("@Status", (int)state.Status);
            command.Parameters.AddWithValue(
                "@Configuration",
                state.Configuration != null ? JsonConvert.SerializeObject(state.Configuration) : (object)DBNull.Value);

            await command.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// 异步根据JobID获取爬取状态.
        /// </summary>
        /// <param name="jobId">作业ID.</param>
        /// <returns>爬取状态.</returns>
        public async Task<CrawlState?> GetCrawlStateAsync(string? jobId)
        {
            if (string.IsNullOrEmpty(jobId))
            {
                return null;
            }

            var command = new SQLiteCommand(
                "SELECT * FROM CrawlStates WHERE JobId = @JobId",
                this.connection);

            command.Parameters.AddWithValue("@JobId", jobId);

            using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return new CrawlState
                {
                    JobId = reader["JobId"].ToString()!,
                    StartTime = Convert.ToDateTime(reader["StartTime"]),
                    EndTime = reader["EndTime"] == DBNull.Value ? null : Convert.ToDateTime(reader["EndTime"]),
                    TotalUrlsDiscovered = Convert.ToInt32(reader["TotalUrlsDiscovered"]),
                    TotalUrlsProcessed = Convert.ToInt32(reader["TotalUrlsProcessed"]),
                    TotalErrors = Convert.ToInt32(reader["TotalErrors"]),
                    Statistics = JsonConvert.DeserializeObject<CrawlStatistics>(
                        reader["Statistics"]?.ToString() ?? "{}"),
                    Status = (CrawlerStatus)Convert.ToInt32(reader["Status"]),
                };
            }

            return null;
        }

        /// <summary>
        /// 异步保存URL状态.
        /// </summary>
        /// <param name="state">URL状态.</param>
        /// <returns>任务.</returns>
        public async Task SaveUrlStateAsync(UrlState state)
        {
            await this.SaveUrlStateAsync(state, null);
        }

        /// <summary>
        /// 异步根据URL获取URL状态.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>URL状态.</returns>
        public async Task<UrlState?> GetUrlStateAsync(string url)
        {
            var command = new SQLiteCommand(
                "SELECT * FROM UrlStates WHERE Url = @Url",
                this.connection);

            command.Parameters.AddWithValue("@Url", url);

            using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return new UrlState
                {
                    Url = reader["Url"].ToString()!,
                    DiscoveredAt = Convert.ToDateTime(reader["DiscoveredAt"]),
                    ProcessedAt = reader["ProcessedAt"] == DBNull.Value ? null : Convert.ToDateTime(reader["ProcessedAt"]),
                    StatusCode = Convert.ToInt32(reader["StatusCode"]),
                    ContentLength = Convert.ToInt64(reader["ContentLength"]),
                    ContentType = reader["ContentType"]?.ToString() ?? string.Empty,
                    DownloadTime = TimeSpan.FromMilliseconds(Convert.ToDouble(reader["DownloadTimeMs"])),
                    ErrorMessage = reader["ErrorMessage"]?.ToString() ?? string.Empty,
                    RetryCount = Convert.ToInt32(reader["RetryCount"]),
                };
            }

            return null;
        }

        // 新增方法：获取统计信息

        /// <summary>
        /// 异步保存爬取统计信息.
        /// </summary>
        /// <param name="statistics">爬取统计信息.</param>
        /// <returns>任务. 完成时表示统计信息已保存.</returns>
        public async Task SaveStatisticsAsync(CrawlStatistics statistics)
        {
            try
            {
                // 使用CrawlStates表来存储统计信息，保持与现有架构的一致性
                var command = new SQLiteCommand(
                    @"INSERT OR REPLACE INTO CrawlStates 
                      (JobId, StartTime, EndTime, TotalUrlsDiscovered, TotalUrlsProcessed, TotalErrors, Statistics, Status, Configuration)
                      VALUES (@JobId, @StartTime, @EndTime, @TotalUrlsDiscovered, @TotalUrlsProcessed, @TotalErrors, @Statistics, @Status, @Configuration)",
                    this.connection);

                // 设置参数，使用统计信息中的JobId或生成默认值
                var jobId = string.IsNullOrEmpty(statistics.JobId) ? "default-job" : statistics.JobId;
                command.Parameters.AddWithValue("@JobId", jobId);
                command.Parameters.AddWithValue("@StartTime", DateTime.UtcNow);
                command.Parameters.AddWithValue("@EndTime", DBNull.Value);
                command.Parameters.AddWithValue("@TotalUrlsDiscovered", statistics.TotalUrlsDiscovered);
                command.Parameters.AddWithValue("@TotalUrlsProcessed", statistics.TotalUrlsProcessed);
                command.Parameters.AddWithValue("@TotalErrors", statistics.ErrorCount);
                command.Parameters.AddWithValue("@Statistics", JsonConvert.SerializeObject(statistics));
                command.Parameters.AddWithValue("@Status", (int)CrawlerStatus.Running);
                command.Parameters.AddWithValue("@Configuration", JsonConvert.SerializeObject(new { }));

                await command.ExecuteNonQueryAsync();
                this.logger.LogDebug("Statistics saved to SQLite for job: {JobId}", jobId);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to save statistics to SQLite");
                throw;
            }
        }

        /// <summary>
        /// 异步获取爬取统计信息.
        /// </summary>
        /// <returns>爬取统计信息.</returns>
        public async Task<CrawlStatistics> GetStatisticsAsync()
        {
            var stats = new CrawlStatistics();

            // 获取基本统计
            var basicStatsCommand = new SQLiteCommand(
                @"SELECT 
                    COUNT(*) as TotalUrls,
                    SUM(CASE WHEN IsSuccess = 1 THEN 1 ELSE 0 END) as SuccessCount,
                    SUM(CASE WHEN IsSuccess = 0 THEN 1 ELSE 0 END) as ErrorCount,
                    AVG(DownloadTimeMs) as AvgDownloadTime,
                    SUM(LENGTH(RawData)) as TotalDownloadSize
                  FROM CrawlResults",
                this.connection);

            using (var reader = await basicStatsCommand.ExecuteReaderAsync())
            {
                if (await reader.ReadAsync())
                {
                    stats.TotalUrlsProcessed = Convert.ToInt32(reader["TotalUrls"]);
                    stats.SuccessCount = Convert.ToInt32(reader["SuccessCount"]);
                    stats.ErrorCount = Convert.ToInt32(reader["ErrorCount"]);
                    stats.AverageDownloadTimeMs = reader["AvgDownloadTime"] == DBNull.Value ? 0 : Convert.ToDouble(reader["AvgDownloadTime"]);
                    stats.TotalDownloadSize = reader["TotalDownloadSize"] == DBNull.Value ? 0 : Convert.ToInt64(reader["TotalDownloadSize"]);
                }
            }

            // 获取域名统计
            var domainStatsCommand = new SQLiteCommand(
                @"SELECT 
                    substr(Url, 1, instr(substr(Url, 9), '/') + 8) as Domain,
                    COUNT(*) as UrlsProcessed,
                    SUM(CASE WHEN IsSuccess = 1 THEN 1 ELSE 0 END) as SuccessCount,
                    SUM(CASE WHEN IsSuccess = 0 THEN 1 ELSE 0 END) as ErrorCount,
                    AVG(DownloadTimeMs) as AvgDownloadTime,
                    SUM(LENGTH(RawData)) as TotalDownloadSize
                  FROM CrawlResults 
                  GROUP BY Domain",
                this.connection);

            using (var reader = await domainStatsCommand.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    var domain = reader["Domain"].ToString();
                    if (string.IsNullOrEmpty(domain))
                    {
                        continue;
                    }

                    stats.DomainStats[domain] = new DomainStatistics
                    {
                        UrlsProcessed = Convert.ToInt32(reader["UrlsProcessed"]),
                        SuccessCount = Convert.ToInt32(reader["SuccessCount"]),
                        ErrorCount = Convert.ToInt32(reader["ErrorCount"]),
                        AverageDownloadTimeMs = reader["AvgDownloadTime"] == DBNull.Value ? 0 : Convert.ToDouble(reader["AvgDownloadTime"]),
                        TotalDownloadSize = reader["TotalDownloadSize"] == DBNull.Value ? 0 : Convert.ToInt64(reader["TotalDownloadSize"]),
                    };
                }
            }

            stats.LastUpdateTime = DateTime.UtcNow;
            return stats;
        }

        // 新增方法：清空所有数据

        /// <summary>
        /// 异步清空所有数据.
        /// </summary>
        /// <returns>任务.</returns>
        public async Task ClearAllAsync()
        {
            using var transaction = this.connection.BeginTransaction();

            try
            {
                var tables = new[] { "CrawlResults", "CrawlStates", "UrlStates", "ExtractedData", "Links", "Images", "Metadata" };

                foreach (var table in tables)
                {
                    var command = new SQLiteCommand($"DELETE FROM {table}", this.connection, transaction);
                    await command.ExecuteNonQueryAsync();
                }

                // 重置自增ID
                var resetCommand = new SQLiteCommand("DELETE FROM sqlite_sequence", this.connection, transaction);
                await resetCommand.ExecuteNonQueryAsync();

                transaction.Commit();
                this.logger.LogInformation("Cleared all data from database");
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                this.logger.LogError(ex, "Failed to clear database");
                throw;
            }
        }

        // 新增方法：备份数据库

        /// <summary>
        /// 异步备份数据库.
        /// </summary>
        /// <param name="backupPath">备份路径.</param>
        /// <returns>任务.</returns>
        public async Task BackupAsync(string backupPath)
        {
            try
            {
                if (File.Exists(backupPath))
                {
                    File.Delete(backupPath);
                }

                using var backupConnection = new SQLiteConnection($"Data Source={backupPath};Version=3;");
                await backupConnection.OpenAsync();

                this.connection.BackupDatabase(backupConnection, "main", "main", -1, null, 0);

                this.logger.LogInformation("Database backed up to: {BackupPath}", backupPath);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to backup database to {BackupPath}", backupPath);
                throw;
            }
        }

        /// <summary>
        /// 释放资源.
        /// </summary>
        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// 异步关闭存储.
        /// </summary>
        /// <returns>任务.</returns>
        /// <remarks>
        /// 这里不释放连接：引擎每停一轮爬取都会调用一次，而监控端（/health、/status、
        /// 历史查询、后台维护任务）用的是同一个实例。释放掉之后长驻进程就再也读不到历史
        /// （实测 /statistics 报 "Cannot access a disposed object"、/status 长期停在
        /// storageState=Unreadable，只能重启进程）。连接随实例走，由容器在进程退出时
        /// 通过 Dispose 释放。
        /// </remarks>
        public Task ShutdownAsync()
        {
            this.logger.LogInformation("SQLite storage shutdown (connection retained for live readers)");
            return Task.CompletedTask;
        }

        /// <summary>
        /// 释放资源.
        /// </summary>
        /// <param name="disposing">是否释放托管资源.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!this.disposed)
            {
                if (disposing)
                {
                    this.connection?.Close();
                    this.connection?.Dispose();
                }

                this.disposed = true;
            }
        }

        /// <summary>
        /// 异步保存URL状态.
        /// </summary>
        /// <param name="state">URL状态.</param>
        /// <param name="transaction">SQLite事务.</param>
        /// <returns>任务.</returns>
        private async Task SaveUrlStateAsync(UrlState state, SQLiteTransaction? transaction)
        {
            var commandText = @"INSERT OR REPLACE INTO UrlStates 
                              (Url, DiscoveredAt, ProcessedAt, StatusCode, ContentLength, ContentType, DownloadTimeMs, ErrorMessage, RetryCount)
                              VALUES (@Url, @DiscoveredAt, @ProcessedAt, @StatusCode, @ContentLength, @ContentType, @DownloadTimeMs, @ErrorMessage, @RetryCount)";

            SQLiteCommand command;
            if (transaction != null)
            {
                command = new SQLiteCommand(commandText, this.connection, transaction);
            }
            else
            {
                command = new SQLiteCommand(commandText, this.connection);
            }

            command.Parameters.AddWithValue("@Url", state.Url);
            command.Parameters.AddWithValue("@DiscoveredAt", state.DiscoveredAt);
            command.Parameters.AddWithValue("@ProcessedAt", state.ProcessedAt ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@StatusCode", state.StatusCode);
            command.Parameters.AddWithValue("@ContentLength", state.ContentLength);
            command.Parameters.AddWithValue("@ContentType", state.ContentType ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@DownloadTimeMs", state.DownloadTime.TotalMilliseconds);
            command.Parameters.AddWithValue("@ErrorMessage", state.ErrorMessage ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@RetryCount", state.RetryCount);

            await command.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// 创建数据库表.
        /// </summary>
        /// <returns>任务.</returns>
        private async Task CreateTablesAsync()
        {
            var commands = new[]
            {
                // CrawlResults 表 - 存储爬取结果
                @"CREATE TABLE IF NOT EXISTS CrawlResults (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Url TEXT UNIQUE NOT NULL,
                    Content TEXT,
                    RawData BLOB,
                    ContentType TEXT,
                    StatusCode INTEGER,
                    DownloadTimeMs INTEGER,
                    ProcessedAt DATETIME DEFAULT CURRENT_TIMESTAMP,
                    Depth INTEGER DEFAULT 0,
                    Referrer TEXT,
                    Title TEXT,
                    TextContent TEXT,
                    ErrorMessage TEXT,
                    IsSuccess INTEGER DEFAULT 1,
                    ContentFile TEXT,
                    ContentSha256 TEXT,
                    ContentLength INTEGER DEFAULT 0,
                    IsTruncated INTEGER DEFAULT 0,
                    FinalUrl TEXT
                )",

                // CrawlStates 表 - 存储爬虫状态
                @"CREATE TABLE IF NOT EXISTS CrawlStates (
                    JobId TEXT PRIMARY KEY,
                    StartTime DATETIME NOT NULL,
                    EndTime DATETIME,
                    TotalUrlsDiscovered INTEGER DEFAULT 0,
                    TotalUrlsProcessed INTEGER DEFAULT 0,
                    TotalErrors INTEGER DEFAULT 0,
                    Statistics TEXT,
                    Status INTEGER NOT NULL,
                    Configuration TEXT
                )",

                // UrlStates 表 - 存储URL状态
                @"CREATE TABLE IF NOT EXISTS UrlStates (
                    Url TEXT PRIMARY KEY,
                    DiscoveredAt DATETIME NOT NULL,
                    ProcessedAt DATETIME,
                    StatusCode INTEGER,
                    ContentLength INTEGER,
                    ContentType TEXT,
                    DownloadTimeMs INTEGER,
                    ErrorMessage TEXT,
                    RetryCount INTEGER DEFAULT 0
                )",

                // ExtractedData 表 - 存储提取的数据
                @"CREATE TABLE IF NOT EXISTS ExtractedData (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Url TEXT NOT NULL,
                    DataKey TEXT NOT NULL,
                    DataValue TEXT,
                    DataType TEXT,
                    FOREIGN KEY (Url) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                )",

                // Links 表 - 存储链接关系
                @"CREATE TABLE IF NOT EXISTS Links (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    SourceUrl TEXT NOT NULL,
                    TargetUrl TEXT NOT NULL,
                    LinkText TEXT,
                    FOREIGN KEY (SourceUrl) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                )",

                // Images 表 - 存储图片信息
                @"CREATE TABLE IF NOT EXISTS Images (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Url TEXT NOT NULL,
                    ImageUrl TEXT NOT NULL,
                    AltText TEXT,
                    FOREIGN KEY (Url) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                )",

                // Metadata 表 - 存储自定义元数据
                @"CREATE TABLE IF NOT EXISTS Metadata (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Url TEXT NOT NULL,
                    MetaKey TEXT NOT NULL,
                    MetaValue TEXT,
                    FOREIGN KEY (Url) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                )",

                // ApiResponseIndex 表 - 后台接口捕获的跨页索引
                @"CREATE TABLE IF NOT EXISTS ApiResponseIndex (
                    PageUrl TEXT NOT NULL,
                    ApiUrl TEXT NOT NULL,
                    PageHost TEXT,
                    StatusCode INTEGER DEFAULT 0,
                    ContentType TEXT,
                    OriginalLength INTEGER DEFAULT 0,
                    IsTruncated INTEGER DEFAULT 0,
                    BodySnippet TEXT,
                    CapturedAt DATETIME,
                    PRIMARY KEY (PageUrl, ApiUrl)
                )",
            };

            foreach (var commandText in commands)
            {
                try
                {
                    using var command = new SQLiteCommand(commandText, this.connection);
                    await command.ExecuteNonQueryAsync();
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to execute SQL command: {Command}", commandText);
                }
            }

            await this.CreateIndexesAsync();
            await this.EnableForeignKeysAsync();
        }

        /// <summary>
        /// 异步列出所有被记录引用过的内容块路径（供 blob 垃圾回收比对）.
        /// </summary>
        /// <returns>去重后的相对路径集合.</returns>
        public async Task<IReadOnlyCollection<string>> GetReferencedContentFilesAsync()
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await this.dbLock.WaitAsync();
            try
            {
                using var command = new SQLiteCommand(
                    "SELECT DISTINCT ContentFile FROM CrawlResults WHERE ContentFile IS NOT NULL AND ContentFile <> ''",
                    this.connection);
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    if (!reader.IsDBNull(0))
                    {
                        referenced.Add(reader.GetString(0));
                    }
                }
            }
            finally
            {
                this.dbLock.Release();
            }

            return referenced;
        }

        /// <summary>
        /// 按处理时间倒序分页读取结果.
        /// </summary>
        /// <param name="offset">跳过条数.</param>
        /// <param name="limit">本页条数.</param>
        /// <param name="onlyFailures">只返回失败记录.</param>
        /// <returns>结果列表.</returns>
        public async Task<IReadOnlyList<CrawlResult>> GetRecentAsync(int offset, int limit, bool onlyFailures = false)
        {
            var results = new List<CrawlResult>();

            await this.dbLock.WaitAsync();
            try
            {
                using var command = new SQLiteCommand(
                    @"SELECT * FROM CrawlResults
                      WHERE (@OnlyFailures = 0 OR IsSuccess = 0)
                      ORDER BY ProcessedAt DESC
                      LIMIT @Limit OFFSET @Offset",
                    this.connection);
                command.Parameters.AddWithValue("@OnlyFailures", onlyFailures ? 1 : 0);
                command.Parameters.AddWithValue("@Limit", Math.Max(0, limit));
                command.Parameters.AddWithValue("@Offset", Math.Max(0, offset));

                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var result = await this.ReadCrawlResultAsync((SQLiteDataReader)reader);
                    if (result != null)
                    {
                        results.Add(result);
                    }
                }
            }
            finally
            {
                this.dbLock.Release();
            }

            return results;
        }

        /// <summary>
        /// 汇总错误情况：总数、失败数、按状态码聚合后再映射成错误类型.
        /// </summary>
        /// <returns>错误汇总.</returns>
        public async Task<CrawlErrorSummary> GetErrorSummaryAsync()
        {
            long total = 0;
            var buckets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            await this.dbLock.WaitAsync();
            try
            {
                using (var totalCommand = new SQLiteCommand("SELECT COUNT(*) FROM CrawlResults", this.connection))
                {
                    total = Convert.ToInt64(await totalCommand.ExecuteScalarAsync() ?? 0L);
                }

                using var command = new SQLiteCommand(
                    @"SELECT StatusCode, COUNT(*) FROM CrawlResults
                      WHERE IsSuccess = 0
                      GROUP BY StatusCode",
                    this.connection);
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var statusCode = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0));
                    var count = Convert.ToInt32(reader.GetValue(1));
                    var type = ErrorClassifier.Classify(statusCode, null);
                    buckets[type] = buckets.TryGetValue(type, out var existing) ? existing + count : count;
                }
            }
            finally
            {
                this.dbLock.Release();
            }

            return CrawlErrorSummary.FromBuckets(total, buckets);
        }

        /// <summary>
        /// 为已存在的旧库补列（CREATE TABLE IF NOT EXISTS 不会改动已有表）.
        /// </summary>
        /// <returns>任务.</returns>
        private async Task EnsureCrawlResultColumnsAsync()
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var command = new SQLiteCommand("PRAGMA table_info(CrawlResults)", this.connection))
            using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    existing.Add(reader["name"]?.ToString() ?? string.Empty);
                }
            }

            var additions = new (string Name, string Ddl)[]
            {
                ("ContentFile", "ALTER TABLE CrawlResults ADD COLUMN ContentFile TEXT"),
                ("ContentSha256", "ALTER TABLE CrawlResults ADD COLUMN ContentSha256 TEXT"),
                ("ContentLength", "ALTER TABLE CrawlResults ADD COLUMN ContentLength INTEGER DEFAULT 0"),
                ("IsTruncated", "ALTER TABLE CrawlResults ADD COLUMN IsTruncated INTEGER DEFAULT 0"),

                // 旧库补这一列后，历史行的 FinalUrl 是 NULL —— 读侧按空串处理，
                // 消费方走 EffectiveUrl（空则退回 Url），行为与补列前一致。
                ("FinalUrl", "ALTER TABLE CrawlResults ADD COLUMN FinalUrl TEXT"),
            };

            foreach (var (name, ddl) in additions)
            {
                if (existing.Contains(name))
                {
                    continue;
                }

                using var command = new SQLiteCommand(ddl, this.connection);
                await command.ExecuteNonQueryAsync();
                this.logger.LogInformation("SQLite 旧库补列：CrawlResults.{Column}", name);
            }
        }

        /// <summary>
        /// 创建数据库索引.
        /// </summary>
        /// <returns>任务.</returns>
        private async Task CreateIndexesAsync()
        {
            var indexCommands = new[]
            {
                "CREATE INDEX IF NOT EXISTS IX_CrawlResults_Url ON CrawlResults(Url)",
                "CREATE INDEX IF NOT EXISTS IX_CrawlResults_ProcessedAt ON CrawlResults(ProcessedAt)",
                "CREATE INDEX IF NOT EXISTS IX_CrawlResults_Depth ON CrawlResults(Depth)",
                "CREATE INDEX IF NOT EXISTS IX_CrawlResults_StatusCode ON CrawlResults(StatusCode)",
                "CREATE INDEX IF NOT EXISTS IX_UrlStates_Url ON UrlStates(Url)",
                "CREATE INDEX IF NOT EXISTS IX_UrlStates_ProcessedAt ON UrlStates(ProcessedAt)",
                "CREATE INDEX IF NOT EXISTS IX_Links_SourceUrl ON Links(SourceUrl)",
                "CREATE INDEX IF NOT EXISTS IX_Links_TargetUrl ON Links(TargetUrl)",
                "CREATE INDEX IF NOT EXISTS IX_ExtractedData_Url ON ExtractedData(Url)",
                "CREATE INDEX IF NOT EXISTS IX_ExtractedData_Key ON ExtractedData(DataKey)",
                "CREATE INDEX IF NOT EXISTS IX_Images_Url ON Images(Url)",
                "CREATE INDEX IF NOT EXISTS IX_Metadata_Url ON Metadata(Url)",
                "CREATE INDEX IF NOT EXISTS IX_ApiResponseIndex_Host ON ApiResponseIndex(PageHost)",
                "CREATE INDEX IF NOT EXISTS IX_ApiResponseIndex_CapturedAt ON ApiResponseIndex(CapturedAt)",
            };

            foreach (var indexCommand in indexCommands)
            {
                try
                {
                    using var command = new SQLiteCommand(indexCommand, this.connection);
                    await command.ExecuteNonQueryAsync();
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to create index: {Index}", indexCommand);
                }
            }
        }

        /// <summary>
        /// 启用外键约束.
        /// </summary>
        /// <returns>任务.</returns>
        private async Task EnableForeignKeysAsync()
        {
            try
            {
                using var command = new SQLiteCommand("PRAGMA foreign_keys = ON", this.connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to enable foreign keys");
            }
        }

        /// <summary>
        /// 异步保存提取的数据.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <param name="extractedData">提取的数据.</param>
        /// <param name="transaction">数据库事务.</param>
        /// <returns>任务.</returns>
        private async Task SaveExtractedDataAsync(string url, Dictionary<string, object> extractedData, SQLiteTransaction transaction)
        {
            // 先删除旧的提取数据
            var deleteCommand = new SQLiteCommand("DELETE FROM ExtractedData WHERE Url = @Url", this.connection, transaction);
            deleteCommand.Parameters.AddWithValue("@Url", url);
            await deleteCommand.ExecuteNonQueryAsync();

            // 插入新的提取数据
            foreach (var data in extractedData)
            {
                var insertCommand = new SQLiteCommand(
                    @"INSERT INTO ExtractedData (Url, DataKey, DataValue, DataType)
                      VALUES (@Url, @Key, @Value, @Type)",
                    this.connection,
                    transaction);

                insertCommand.Parameters.AddWithValue("@Url", url);
                insertCommand.Parameters.AddWithValue("@Key", data.Key);

                var value = SerializeExtractedValue(data.Value);
                insertCommand.Parameters.AddWithValue("@Value", value);
                insertCommand.Parameters.AddWithValue("@Type", data.Value?.GetType().Name ?? "String");

                await insertCommand.ExecuteNonQueryAsync();
            }
        }

        /// <summary>
        /// 异步保存链接.
        /// </summary>
        /// <param name="sourceUrl">源URL.</param>
        /// <param name="links">链接列表.</param>
        /// <param name="transaction">数据库事务.</param>
        /// <returns>任务.</returns>
        private async Task SaveLinksAsync(string sourceUrl, List<string> links, SQLiteTransaction transaction)
        {
            // 先删除旧的链接
            var deleteCommand = new SQLiteCommand("DELETE FROM Links WHERE SourceUrl = @SourceUrl", this.connection, transaction);
            deleteCommand.Parameters.AddWithValue("@SourceUrl", sourceUrl);
            await deleteCommand.ExecuteNonQueryAsync();

            // 插入新的链接
            foreach (var link in links)
            {
                var insertCommand = new SQLiteCommand(
                    @"INSERT OR IGNORE INTO Links (SourceUrl, TargetUrl)
                      VALUES (@SourceUrl, @TargetUrl)",
                    this.connection,
                    transaction);

                insertCommand.Parameters.AddWithValue("@SourceUrl", sourceUrl);
                insertCommand.Parameters.AddWithValue("@TargetUrl", link);

                await insertCommand.ExecuteNonQueryAsync();
            }
        }

        /// <summary>
        /// 异步保存图片.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <param name="images">图片列表.</param>
        /// <param name="transaction">数据库事务.</param>
        /// <returns>任务.</returns>
        private async Task SaveImagesAsync(string url, List<string> images, SQLiteTransaction transaction)
        {
            // 先删除旧的图片
            var deleteCommand = new SQLiteCommand("DELETE FROM Images WHERE Url = @Url", this.connection, transaction);
            deleteCommand.Parameters.AddWithValue("@Url", url);
            await deleteCommand.ExecuteNonQueryAsync();

            // 插入新的图片
            foreach (var imageUrl in images)
            {
                var insertCommand = new SQLiteCommand(
                    @"INSERT INTO Images (Url, ImageUrl)
                      VALUES (@Url, @ImageUrl)",
                    this.connection,
                    transaction);

                insertCommand.Parameters.AddWithValue("@Url", url);
                insertCommand.Parameters.AddWithValue("@ImageUrl", imageUrl);

                await insertCommand.ExecuteNonQueryAsync();
            }
        }

        /// <summary>
        /// 异步读取爬取结果.
        /// </summary>
        /// <param name="reader">SQLite数据读取器.</param>
        /// <returns>爬取结果.</returns>
        private async Task<CrawlResult?> ReadCrawlResultAsync(SQLiteDataReader reader)
        {
            try
            {
                var url = reader["Url"].ToString();
                if (url == null)
                {
                    return null;
                }

                var result = new CrawlResult
                {
                    Request = new CrawlRequest
                    {
                        Url = url ?? string.Empty,
                        Depth = Convert.ToInt32(reader["Depth"]),
                        Referrer = reader["Referrer"]?.ToString() ?? string.Empty,
                    },
                    DownloadResult = new DownloadResult
                    {
                        Url = url ?? string.Empty,
                        Content = reader["Content"]?.ToString() ?? string.Empty,
                        RawData = reader["RawData"] as byte[] ?? [],
                        ContentFile = reader["ContentFile"]?.ToString() ?? string.Empty,
                        ContentSha256 = reader["ContentSha256"]?.ToString() ?? string.Empty,
                        ContentLength = reader["ContentLength"] == DBNull.Value ? 0 : Convert.ToInt64(reader["ContentLength"]),
                        IsTruncated = reader["IsTruncated"] != DBNull.Value && Convert.ToInt32(reader["IsTruncated"]) == 1,

                        // 补列前写入的历史行这一列为 NULL，按空串处理，
                        // 消费方走 EffectiveUrl（空则退回 Url），与补列前行为一致。
                        FinalUrl = reader["FinalUrl"]?.ToString() ?? string.Empty,
                        ContentType = reader["ContentType"]?.ToString() ?? string.Empty,
                        StatusCode = Convert.ToInt32(reader["StatusCode"]),
                        DownloadTimeMs = Convert.ToInt64(reader["DownloadTimeMs"]),
                        ErrorMessage = reader["ErrorMessage"]?.ToString() ?? string.Empty,
                        IsSuccess = Convert.ToInt32(reader["IsSuccess"]) == 1,
                    },
                    ProcessedAt = Convert.ToDateTime(reader["ProcessedAt"]),
                    ParseResult = new ParseResult
                    {
                        Title = reader["Title"]?.ToString() ?? string.Empty,
                        TextContent = reader["TextContent"]?.ToString() ?? string.Empty,
                    },
                };

                // 加载提取的数据
                result.ParseResult.ExtractedData = await this.GetExtractedDataAsync(url!);

                // 加载链接
                result.ParseResult.Links = await this.GetLinksAsync(url!);

                // 加载图片
                result.ParseResult.Images = await this.GetImagesAsync(url!);

                return result;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to read crawl result from database");
                return null;
            }
        }

        /// <summary>
        /// 异步根据URL获取提取的数据.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>提取的数据字典.</returns>
        private async Task<Dictionary<string, object>> GetExtractedDataAsync(string url)
        {
            var data = new Dictionary<string, object>();

            var command = new SQLiteCommand(
                "SELECT DataKey, DataValue FROM ExtractedData WHERE Url = @Url",
                this.connection);

            command.Parameters.AddWithValue("@Url", url);

            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var key = reader["DataKey"].ToString();
                if (key == null)
                {
                    continue;
                }

                var value = reader["DataValue"]?.ToString();

                data[key!] = value ?? string.Empty;
            }

            return data;
        }

        /// <summary>
        /// 异步根据URL获取链接.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>链接列表.</returns>
        private async Task<List<string>> GetLinksAsync(string url)
        {
            var links = new List<string>();

            var command = new SQLiteCommand(
                "SELECT TargetUrl FROM Links WHERE SourceUrl = @SourceUrl",
                this.connection);

            command.Parameters.AddWithValue("@SourceUrl", url);

            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var link = reader["TargetUrl"].ToString();
                if (link == null)
                {
                    continue;
                }

                links.Add(link);
            }

            return links;
        }

        /// <summary>
        /// 异步根据URL获取图片.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>图片列表.</returns>
        private async Task<List<string>> GetImagesAsync(string url)
        {
            var images = new List<string>();

            var command = new SQLiteCommand(
                "SELECT ImageUrl FROM Images WHERE Url = @Url",
                this.connection);

            command.Parameters.AddWithValue("@Url", url);

            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var imageUrl = reader["ImageUrl"].ToString();
                if (imageUrl == null)
                {
                    continue;
                }

                images.Add(imageUrl);
            }

            return images;
        }

        /// <summary>
        /// SQLite参数集合包装器，用于简化参数设置.
        /// </summary>
        private class SQLiteParameterCollectionWrapper
        {
            private readonly SQLiteParameterCollection parameters;

            /// <summary>
            /// 初始化 <see cref="SQLiteParameterCollectionWrapper"/> 类的新实例.
            /// </summary>
            /// <param name="parameters">SQLite参数集合.</param>
            public SQLiteParameterCollectionWrapper(SQLiteParameterCollection parameters)
            {
                this.parameters = parameters ?? throw new ArgumentNullException(nameof(parameters), "参数集合不能为空");
            }

            public SQLiteParameter this[string name]
            {
                get { return this.parameters[name]; }
            }
        }
    }
}