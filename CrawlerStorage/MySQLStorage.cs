// <copyright file="MySQLStorage.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerStorage
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerEntity.Enums;
    using CrawlerFramework.CrawlerEntity.Models;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
    using MySql.Data.MySqlClient;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// MySQL 存储实现，用于存储爬取结果和元数据.
    /// </summary>
    public class MySQLStorage : IStorageProvider, IMetadataStore, IApiResponseIndex, IRawDataMaintenance, IDisposable
    {
        /// <summary>
        /// 是否已完成初始化.
        /// </summary>
        private bool initialized;
        /// <summary>
        /// MySQL 数据库连接.
        /// </summary>
        private readonly MySqlConnection connection;

        /// <summary>
        /// 连接访问串行锁：MySqlConnection 非线程安全，多 worker 并发写入时必须互斥.
        /// </summary>
        private readonly SemaphoreSlim dbLock = new(1, 1);

        /// <summary>
        /// 日志记录器.
        /// </summary>
        private readonly ILogger<MySQLStorage> logger;

        /// <summary>
        /// 带索引的 URL 列长度上限（utf8mb4 下 768*4=3072 字节，InnoDB 索引硬限制）.
        /// </summary>
        private const int MaxIndexedUrlLength = 768;

        /// <summary>
        /// 不带索引的长 URL 列长度上限（Referrer/TargetUrl/ImageUrl）.
        /// </summary>
        private const int MaxLongUrlLength = 2048;

        /// <summary>
        /// 连接字符串.
        /// </summary>
        private readonly string connectionString;

        /// <summary>
        /// 是否已释放.
        /// </summary>
        private bool disposed = false;

        /// <summary>
        /// Initializes a new instance of the <see cref="MySQLStorage"/> class.
        /// 构造函数.
        /// </summary>
        /// <param name="connectionString">数据库连接字符串. 默认为 "Server=localhost;Database=crawler;Uid=root;Pwd=root;".</param>
        /// <param name="logger">日志记录器. 默认为新的 Logger&lt;MySQLStorage&gt; 实例.</param>
        public MySQLStorage(string? connectionString, ILogger<MySQLStorage>? logger)
        {
            this.connectionString = connectionString ?? "Server=localhost;Database=crawler;Uid=root;Pwd=root;";
            this.logger = logger ?? NullLogger<MySQLStorage>.Instance;
            this.connection = new MySqlConnection(this.connectionString);
        }

        /// <summary>
        /// 初始化数据库.
        /// </summary>
        /// <returns>任务.</returns>
        public async Task InitializeAsync()
        {
            // Monitor 启动时初始化一次，/start 又会初始化一次：
            // MySqlConnection 重复 OpenAsync 会抛 "The connection is already open"，
            // 以前第二次初始化直接把 /start 打成 500，和 SQLite 是同一个坑.
            // 这里不能用 AcquireAsync：库还不存在时就打开正式连接会抛 Unknown database
            await this.dbLock.WaitAsync();
            try
            {
                if (this.initialized)
                {
                    return;
                }

                if (this.connection.State != ConnectionState.Open)
                {
                    // 连接串里带了 Database=crawler 时，库不存在会直接抛 Unknown database，
                    // 所以先以不带库的连接建库（utf8mb4），再打开正式的连接。
                    var builder = new MySqlConnectionStringBuilder(this.connectionString);
                    var database = builder.Database;
                    if (!string.IsNullOrWhiteSpace(database))
                    {
                        var serverBuilder = new MySqlConnectionStringBuilder(this.connectionString)
                        {
                            Database = string.Empty,
                        };

                        using var bootstrap = new MySqlConnection(serverBuilder.ConnectionString);
                        await bootstrap.OpenAsync();
                        using var createDatabase = new MySqlCommand(
                            $"CREATE DATABASE IF NOT EXISTS `{database.Replace("`", "``")}` CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci",
                            bootstrap);
                        await createDatabase.ExecuteNonQueryAsync();
                    }

                    await this.connection.OpenAsync();
                }

                await this.CreateTablesAsync();
                await this.EnsureCrawlResultColumnsAsync();
                await this.EnsureExtractedDataColumnsAsync();
                this.initialized = true;
                this.logger.LogInformation("MySQL storage initialized with connection string: {ConnectionString}", this.connectionString);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to initialize MySQL storage");
                throw;
            }
            finally
            {
                this.dbLock.Release();
            }
        }

        /// <summary>
        /// 取连接锁，并确保连接处于打开状态.
        /// </summary>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>任务.</returns>
        /// <remarks>
        /// 引擎每轮跑完都会调用 <see cref="ShutdownAsync"/> 关连接，而 Monitor 的查询端点复用同一个存储实例。
        /// 不在取锁时自动重开，跑完一轮之后 /api/Monitor/status 就会永久报 "Connection must be valid and open"。
        /// </remarks>
        private async Task AcquireAsync(CancellationToken cancellationToken = default)
        {
            await this.dbLock.WaitAsync(cancellationToken);
            try
            {
                if (this.connection.State != ConnectionState.Open)
                {
                    await this.connection.OpenAsync(cancellationToken);
                }
            }
            catch
            {
                this.dbLock.Release();
                throw;
            }
        }

        /// <summary>
        /// 在连接锁内执行一次数据库操作.
        /// </summary>
        /// <typeparam name="T">返回值类型.</typeparam>
        /// <param name="action">实际操作.</param>
        /// <returns>操作结果.</returns>
        /// <remarks>
        /// <see cref="MySqlConnection"/> 非线程安全，而且一条连接上同时只能存在一个打开的 DataReader。
        /// 读接口不加锁时，爬取进行中访问 /api/Monitor/status 会直接报
        /// "There is already an open DataReader associated with this Connection".
        /// </remarks>
        private async Task<T> WithLockAsync<T>(Func<Task<T>> action)
        {
            await this.AcquireAsync();
            try
            {
                return await action();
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
        /// <returns>任务. 完成时表示爬取结果已保存.</returns>
        public async Task SaveAsync(CrawlResult result)
        {
            await this.BatchSaveAsync([result]);
        }

        /// <summary>
        /// 异步批量保存爬取结果.
        /// </summary>
        /// <param name="results">爬取结果列表.</param>
        /// <returns>任务. 完成时表示爬取结果列表已保存.</returns>
        public async Task BatchSaveAsync(List<CrawlResult> results)
        {
            if (results == null || results.Count == 0)
            {
                return;
            }

            // 超长 URL 不能进库：Url 列是 VARCHAR(768)（utf8mb4 索引上限），超长会抛 ERROR 1406，
            // 而整批写入在一个事务里，一条超长 URL 会把同批数据全部回滚。这里先剔除并显式告警。
            var persistableResults = new List<CrawlResult>(results.Count);
            var skippedForLength = 0;
            foreach (var result in results)
            {
                if (result.Request.Url.Length > MaxIndexedUrlLength)
                {
                    skippedForLength++;
                    this.logger.LogWarning(
                        "Skip persisting URL longer than {MaxLength} chars ({ActualLength}): {Url}",
                        MaxIndexedUrlLength,
                        result.Request.Url.Length,
                        result.Request.Url);
                    continue;
                }

                persistableResults.Add(result);
            }

            if (skippedForLength > 0)
            {
                this.logger.LogWarning(
                    "{Skipped} of {Total} results skipped because the URL exceeds the {MaxLength}-char column limit",
                    skippedForLength,
                    results.Count,
                    MaxIndexedUrlLength);
            }

            if (persistableResults.Count == 0)
            {
                return;
            }

            // MySqlConnection 非线程安全：同一连接上的写入必须串行，避免多 worker 并发时互相覆盖事务
            await this.AcquireAsync();
            try
            {
                using var transaction = await this.connection.BeginTransactionAsync();

                try
                {
                // 批量插入CrawlResults
                var crawlResultsCommand = new MySqlCommand(
                    @"INSERT INTO CrawlResults 
                      (Url, Content, RawData, ContentType, StatusCode, DownloadTimeMs, ProcessedAt, Depth, Referrer, Title, TextContent, ErrorMessage, IsSuccess, ContentFile, ContentSha256, ContentLength, IsTruncated, FinalUrl)
                      VALUES (@Url, @Content, @RawData, @ContentType, @StatusCode, @DownloadTimeMs, @ProcessedAt, @Depth, @Referrer, @Title, @TextContent, @ErrorMessage, @IsSuccess, @ContentFile, @ContentSha256, @ContentLength, @IsTruncated, @FinalUrl)
                      ON DUPLICATE KEY UPDATE
                      Content = VALUES(Content),
                      RawData = VALUES(RawData),
                      ContentType = VALUES(ContentType),
                      StatusCode = VALUES(StatusCode),
                      DownloadTimeMs = VALUES(DownloadTimeMs),
                      ProcessedAt = VALUES(ProcessedAt),
                      Depth = VALUES(Depth),
                      Referrer = VALUES(Referrer),
                      Title = VALUES(Title),
                      TextContent = VALUES(TextContent),
                      ErrorMessage = VALUES(ErrorMessage),
                      IsSuccess = VALUES(IsSuccess),
                      ContentFile = VALUES(ContentFile),
                      ContentSha256 = VALUES(ContentSha256),
                      ContentLength = VALUES(ContentLength),
                      IsTruncated = VALUES(IsTruncated),
                      FinalUrl = VALUES(FinalUrl)",
                    this.connection,
                    transaction as MySqlTransaction);

                // 批量插入ExtractedData
                var extractedDataCommand = new MySqlCommand(
                    @"INSERT INTO ExtractedData (Url, DataKey, DataValue, DataType)
                      VALUES (@Url, @Key, @Value, @Type)",
                    this.connection,
                    transaction as MySqlTransaction);

                // 批量插入Links
                var linksCommand = new MySqlCommand(
                    @"INSERT IGNORE INTO Links (SourceUrl, TargetUrl)
                      VALUES (@SourceUrl, @TargetUrl)",
                    this.connection,
                    transaction as MySqlTransaction);

                // 批量插入Images
                var imagesCommand = new MySqlCommand(
                    @"INSERT INTO Images (Url, ImageUrl)
                      VALUES (@Url, @ImageUrl)",
                    this.connection,
                    transaction as MySqlTransaction);

                // 批量插入UrlStates
                var urlStatesCommand = new MySqlCommand(
                    @"INSERT INTO UrlStates 
                      (Url, DiscoveredAt, ProcessedAt, StatusCode, ContentLength, ContentType, DownloadTimeMs, ErrorMessage, RetryCount)
                      VALUES (@Url, @DiscoveredAt, @ProcessedAt, @StatusCode, @ContentLength, @ContentType, @DownloadTimeMs, @ErrorMessage, @RetryCount)
                      ON DUPLICATE KEY UPDATE
                      DiscoveredAt = VALUES(DiscoveredAt),
                      ProcessedAt = VALUES(ProcessedAt),
                      StatusCode = VALUES(StatusCode),
                      ContentLength = VALUES(ContentLength),
                      ContentType = VALUES(ContentType),
                      DownloadTimeMs = VALUES(DownloadTimeMs),
                      ErrorMessage = VALUES(ErrorMessage),
                      RetryCount = VALUES(RetryCount)",
                    this.connection,
                    transaction as MySqlTransaction);

                // 接口索引：同页重爬时先清旧行，再按本次捕获重写
                var deleteApiIndexCommand = new MySqlCommand("DELETE FROM ApiResponseIndex WHERE PageUrl = @PageUrl", this.connection, transaction as MySqlTransaction);
                var apiIndexCommand = new MySqlCommand(
                    @"INSERT INTO ApiResponseIndex
                      (EntryKey, PageUrl, ApiUrl, PageHost, StatusCode, ContentType, OriginalLength, IsTruncated, BodySnippet, CapturedAt)
                      VALUES (@EntryKey, @PageUrl, @ApiUrl, @PageHost, @StatusCode, @ContentType, @OriginalLength, @IsTruncated, @BodySnippet, @CapturedAt)
                      ON DUPLICATE KEY UPDATE
                      PageHost = VALUES(PageHost),
                      StatusCode = VALUES(StatusCode),
                      ContentType = VALUES(ContentType),
                      OriginalLength = VALUES(OriginalLength),
                      IsTruncated = VALUES(IsTruncated),
                      BodySnippet = VALUES(BodySnippet),
                      CapturedAt = VALUES(CapturedAt)",
                    this.connection,
                    transaction as MySqlTransaction);

                foreach (var result in persistableResults)
                {
                    // 插入CrawlResults
                    crawlResultsCommand.Parameters.Clear();
                    crawlResultsCommand.Parameters.AddWithValue("@Url", result.Request.Url);
                    crawlResultsCommand.Parameters.AddWithValue("@Content", result.DownloadResult.Content);
                    crawlResultsCommand.Parameters.AddWithValue("@RawData", result.DownloadResult.RawData is { Length: > 0 } raw ? raw : DBNull.Value);
                    crawlResultsCommand.Parameters.AddWithValue("@ContentType", Truncate(result.DownloadResult.ContentType, 255) is { } contentType ? (object)contentType : DBNull.Value);
                    crawlResultsCommand.Parameters.AddWithValue("@StatusCode", result.DownloadResult.StatusCode);
                    crawlResultsCommand.Parameters.AddWithValue("@DownloadTimeMs", result.DownloadResult.DownloadTimeMs);
                    crawlResultsCommand.Parameters.AddWithValue("@ProcessedAt", result.ProcessedAt == default ? DateTime.UtcNow : result.ProcessedAt);
                    crawlResultsCommand.Parameters.AddWithValue("@Depth", result.Request.Depth);
                    crawlResultsCommand.Parameters.AddWithValue("@Referrer", string.IsNullOrEmpty(result.Request.Referrer) || result.Request.Referrer.Length > MaxLongUrlLength ? DBNull.Value : (object)result.Request.Referrer);
                    crawlResultsCommand.Parameters.AddWithValue("@Title", Truncate(result.ParseResult?.Title, 1024) is { } title ? (object)title : DBNull.Value);
                    crawlResultsCommand.Parameters.AddWithValue("@TextContent", result.ParseResult?.TextContent == null ? DBNull.Value : (object)result.ParseResult.TextContent);
                    crawlResultsCommand.Parameters.AddWithValue("@ErrorMessage", string.IsNullOrEmpty(result.DownloadResult.ErrorMessage) ? DBNull.Value : (object)result.DownloadResult.ErrorMessage);
                    crawlResultsCommand.Parameters.AddWithValue("@IsSuccess", result.DownloadResult.IsSuccess);
                    crawlResultsCommand.Parameters.AddWithValue("@ContentFile", string.IsNullOrEmpty(result.DownloadResult.ContentFile) ? DBNull.Value : result.DownloadResult.ContentFile);
                    crawlResultsCommand.Parameters.AddWithValue("@ContentSha256", string.IsNullOrEmpty(result.DownloadResult.ContentSha256) ? DBNull.Value : result.DownloadResult.ContentSha256);
                    crawlResultsCommand.Parameters.AddWithValue("@ContentLength", result.DownloadResult.ContentLength);
                    crawlResultsCommand.Parameters.AddWithValue("@IsTruncated", result.DownloadResult.IsTruncated);

                    // 列宽 2048：超长地址按列截断而不是让插入失败（与 Referrer 的处理一致）。
                    crawlResultsCommand.Parameters.AddWithValue("@FinalUrl", Truncate(result.DownloadResult.FinalUrl, 2048) is { } finalUrl ? (object)finalUrl : DBNull.Value);
                    await crawlResultsCommand.ExecuteNonQueryAsync();

                    // 插入ExtractedData
                    if (result.ParseResult?.ExtractedData != null)
                    {
                        // 先删除旧数据
                        var deleteExtractedDataCommand = new MySqlCommand("DELETE FROM ExtractedData WHERE Url = @Url", this.connection, transaction as MySqlTransaction);
                        deleteExtractedDataCommand.Parameters.AddWithValue("@Url", result.Request.Url);
                        await deleteExtractedDataCommand.ExecuteNonQueryAsync();

                        foreach (var data in result.ParseResult.ExtractedData)
                        {
                            extractedDataCommand.Parameters.Clear();
                            extractedDataCommand.Parameters.AddWithValue("@Url", result.Request.Url);
                            extractedDataCommand.Parameters.AddWithValue("@Key", Truncate(data.Key, 255) ?? string.Empty);
                            extractedDataCommand.Parameters.AddWithValue("@Value", ExtractedValueSerializer.Serialize(data.Value));
                            extractedDataCommand.Parameters.AddWithValue("@Type", Truncate(data.Value?.GetType().Name, 100) ?? "String");
                            await extractedDataCommand.ExecuteNonQueryAsync();
                        }
                    }

                    // 插入Links
                    if (result.ParseResult?.Links != null)
                    {
                        // 先删除旧数据
                        var deleteLinksCommand = new MySqlCommand("DELETE FROM Links WHERE SourceUrl = @SourceUrl", this.connection, transaction as MySqlTransaction);
                        deleteLinksCommand.Parameters.AddWithValue("@SourceUrl", result.Request.Url);
                        await deleteLinksCommand.ExecuteNonQueryAsync();

                        foreach (var link in result.ParseResult.Links)
                        {
                            if (string.IsNullOrEmpty(link) || link.Length > MaxLongUrlLength)
                            {
                                continue;
                            }

                            linksCommand.Parameters.Clear();
                            linksCommand.Parameters.AddWithValue("@SourceUrl", result.Request.Url);
                            linksCommand.Parameters.AddWithValue("@TargetUrl", link);
                            await linksCommand.ExecuteNonQueryAsync();
                        }
                    }

                    // 插入Images
                    if (result.ParseResult?.Images != null)
                    {
                        // 先删除旧数据
                        var deleteImagesCommand = new MySqlCommand("DELETE FROM Images WHERE Url = @Url", this.connection, transaction as MySqlTransaction);
                        deleteImagesCommand.Parameters.AddWithValue("@Url", result.Request.Url);
                        await deleteImagesCommand.ExecuteNonQueryAsync();

                        foreach (var imageUrl in result.ParseResult.Images)
                        {
                            if (string.IsNullOrEmpty(imageUrl) || imageUrl.Length > MaxLongUrlLength)
                            {
                                continue;
                            }

                            imagesCommand.Parameters.Clear();
                            imagesCommand.Parameters.AddWithValue("@Url", result.Request.Url);
                            imagesCommand.Parameters.AddWithValue("@ImageUrl", imageUrl);
                            await imagesCommand.ExecuteNonQueryAsync();
                        }
                    }

                    // 插入接口索引
                    deleteApiIndexCommand.Parameters.Clear();
                    deleteApiIndexCommand.Parameters.AddWithValue("@PageUrl", result.Request.Url);
                    await deleteApiIndexCommand.ExecuteNonQueryAsync();

                    var capturedAt = result.ProcessedAt == default ? DateTime.UtcNow : result.ProcessedAt;
                    foreach (var entry in ApiResponseIndexFactory.Extract(result)
                        .Select(captured => ApiResponseIndexFactory.CreateEntry(result.Request.Url, captured, capturedAt)))
                    {
                        apiIndexCommand.Parameters.Clear();
                        apiIndexCommand.Parameters.AddWithValue("@EntryKey", BuildApiIndexKey(entry.PageUrl, entry.ApiUrl));
                        apiIndexCommand.Parameters.AddWithValue("@PageUrl", entry.PageUrl);
                        apiIndexCommand.Parameters.AddWithValue("@ApiUrl", Truncate(entry.ApiUrl, MaxIndexedUrlLength));
                        apiIndexCommand.Parameters.AddWithValue("@PageHost", ApiResponseIndexFactory.GetPageHost(entry.PageUrl));
                        apiIndexCommand.Parameters.AddWithValue("@StatusCode", entry.StatusCode);
                        apiIndexCommand.Parameters.AddWithValue("@ContentType", Truncate(entry.ContentType, 255) ?? string.Empty);
                        apiIndexCommand.Parameters.AddWithValue("@OriginalLength", entry.OriginalLength);
                        apiIndexCommand.Parameters.AddWithValue("@IsTruncated", entry.IsTruncated);
                        apiIndexCommand.Parameters.AddWithValue("@BodySnippet", entry.BodySnippet);
                        apiIndexCommand.Parameters.AddWithValue("@CapturedAt", entry.CapturedAt.ToUniversalTime());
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

                    urlStatesCommand.Parameters.Clear();
                    urlStatesCommand.Parameters.AddWithValue("@Url", urlState.Url);
                    urlStatesCommand.Parameters.AddWithValue("@DiscoveredAt", urlState.DiscoveredAt);
                    urlStatesCommand.Parameters.AddWithValue("@ProcessedAt", urlState.ProcessedAt.HasValue ? (object)urlState.ProcessedAt.Value : DBNull.Value);
                    urlStatesCommand.Parameters.AddWithValue("@StatusCode", urlState.StatusCode);
                    urlStatesCommand.Parameters.AddWithValue("@ContentLength", urlState.ContentLength);
                    urlStatesCommand.Parameters.AddWithValue("@ContentType", Truncate(urlState.ContentType, 255) is { Length: > 0 } urlContentType ? (object)urlContentType : DBNull.Value);
                    urlStatesCommand.Parameters.AddWithValue("@DownloadTimeMs", urlState.DownloadTime.TotalMilliseconds);
                    urlStatesCommand.Parameters.AddWithValue("@ErrorMessage", string.IsNullOrEmpty(urlState.ErrorMessage) ? DBNull.Value : (object)urlState.ErrorMessage);
                    urlStatesCommand.Parameters.AddWithValue("@RetryCount", urlState.RetryCount);
                    await urlStatesCommand.ExecuteNonQueryAsync();
                }

                await transaction.CommitAsync();
                this.logger.LogDebug("Batch saved {Count} crawl results to MySQL", results.Count);
            }
            catch (Exception ex)
                {
                    await transaction.RollbackAsync();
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
                // 用 ! 作转义符：MySQL 的 \ 还要再过一层 SQL 字面量转义，写起来容易出错
                sql.Append(" AND (ApiUrl LIKE @Like ESCAPE '!' OR PageUrl LIKE @Like ESCAPE '!' OR BodySnippet LIKE @Like ESCAPE '!')");
            }

            if (!string.IsNullOrEmpty(host))
            {
                sql.Append(" AND PageHost = @Host");
            }

            sql.Append(" ORDER BY CapturedAt DESC, ApiUrl ASC LIMIT @Limit");

            var results = new List<ApiResponseIndexEntry>();

            await this.AcquireAsync(cancellationToken);
            try
            {
                using var command = new MySqlCommand(sql.ToString(), this.connection);
                if (!string.IsNullOrEmpty(keyword))
                {
                    command.Parameters.AddWithValue("@Like", "%" + EscapeLike(keyword) + "%");
                }

                if (!string.IsNullOrEmpty(host))
                {
                    command.Parameters.AddWithValue("@Host", host);
                }

                command.Parameters.AddWithValue("@Limit", take);

                using var reader = (MySqlDataReader)await command.ExecuteReaderAsync(cancellationToken);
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

            await this.AcquireAsync(cancellationToken);
            try
            {
                using var readCommand = new MySqlCommand(
                    @"SELECT e.Url, e.DataValue, r.ProcessedAt
                      FROM ExtractedData e
                      JOIN CrawlResults r ON r.Url = e.Url
                      WHERE e.DataKey = 'apiResponses'",
                    this.connection);

                using var reader = (MySqlDataReader)await readCommand.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (reader.IsDBNull(1))
                    {
                        continue;
                    }

                    var pageUrl = reader.GetString(0);
                    var payload = Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture) ?? string.Empty;
                    var capturedAt = reader.IsDBNull(2)
                        ? DateTime.UtcNow
                        : DateTime.SpecifyKind(Convert.ToDateTime(reader.GetValue(2), CultureInfo.InvariantCulture), DateTimeKind.Utc);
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
                    "API response index rebuild dry run in MySQL: {Kept} of {Total} entries would be written",
                    kept.Count,
                    entries.Count);
                return kept.Count;
            }

            await this.AcquireAsync(cancellationToken);
            try
            {
                using var transaction = await this.connection.BeginTransactionAsync(cancellationToken);
                try
                {
                    using var deleteCommand = new MySqlCommand("DELETE FROM ApiResponseIndex", this.connection, transaction as MySqlTransaction);
                    await deleteCommand.ExecuteNonQueryAsync(cancellationToken);

                    using var insertCommand = new MySqlCommand(
                        @"INSERT INTO ApiResponseIndex
                          (EntryKey, PageUrl, ApiUrl, PageHost, StatusCode, ContentType, OriginalLength, IsTruncated, BodySnippet, CapturedAt)
                          VALUES (@EntryKey, @PageUrl, @ApiUrl, @PageHost, @StatusCode, @ContentType, @OriginalLength, @IsTruncated, @BodySnippet, @CapturedAt)
                          ON DUPLICATE KEY UPDATE
                          PageHost = VALUES(PageHost),
                          StatusCode = VALUES(StatusCode),
                          ContentType = VALUES(ContentType),
                          OriginalLength = VALUES(OriginalLength),
                          IsTruncated = VALUES(IsTruncated),
                          BodySnippet = VALUES(BodySnippet),
                          CapturedAt = VALUES(CapturedAt)",
                        this.connection,
                        transaction as MySqlTransaction);

                    foreach (var entry in kept)
                    {
                        insertCommand.Parameters.Clear();
                        insertCommand.Parameters.AddWithValue("@EntryKey", BuildApiIndexKey(entry.PageUrl, entry.ApiUrl));
                        insertCommand.Parameters.AddWithValue("@PageUrl", entry.PageUrl);
                        insertCommand.Parameters.AddWithValue("@ApiUrl", Truncate(entry.ApiUrl, MaxIndexedUrlLength));
                        insertCommand.Parameters.AddWithValue("@PageHost", ApiResponseIndexFactory.GetPageHost(entry.PageUrl));
                        insertCommand.Parameters.AddWithValue("@StatusCode", entry.StatusCode);
                        insertCommand.Parameters.AddWithValue("@ContentType", Truncate(entry.ContentType, 255) ?? string.Empty);
                        insertCommand.Parameters.AddWithValue("@OriginalLength", entry.OriginalLength);
                        insertCommand.Parameters.AddWithValue("@IsTruncated", entry.IsTruncated);
                        insertCommand.Parameters.AddWithValue("@BodySnippet", entry.BodySnippet);
                        insertCommand.Parameters.AddWithValue("@CapturedAt", entry.CapturedAt.ToUniversalTime());
                        await insertCommand.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await transaction.CommitAsync(cancellationToken);
                }
                catch
                {
                    await transaction.RollbackAsync(cancellationToken);
                    throw;
                }
            }
            finally
            {
                this.dbLock.Release();
            }

            this.logger.LogInformation(
                "API response index rebuilt in MySQL: {Count} of {Total} entries",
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

            var cutoff = (options.CutoffUtc.Kind == DateTimeKind.Utc ? options.CutoffUtc : options.CutoffUtc.ToUniversalTime());
            var max = options.MaxEntries;

            await this.AcquireAsync(cancellationToken);
            try
            {
                if (options.DryRun)
                {
                    using var expiredCommand = new MySqlCommand(
                        "SELECT COUNT(*) FROM ApiResponseIndex WHERE CapturedAt < @Cutoff",
                        this.connection);
                    expiredCommand.Parameters.AddWithValue("@Cutoff", cutoff);
                    var expired = Convert.ToInt32(await expiredCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

                    using var remainingCommand = new MySqlCommand(
                        "SELECT COUNT(*) FROM ApiResponseIndex WHERE CapturedAt >= @Cutoff",
                        this.connection);
                    remainingCommand.Parameters.AddWithValue("@Cutoff", cutoff);
                    var remaining = Convert.ToInt32(await remainingCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

                    return expired + (max > 0 ? Math.Max(0, remaining - max) : 0);
                }

                using var transaction = await this.connection.BeginTransactionAsync(cancellationToken);
                try
                {
                    using var deleteExpired = new MySqlCommand(
                        "DELETE FROM ApiResponseIndex WHERE CapturedAt < @Cutoff",
                        this.connection,
                        transaction as MySqlTransaction);
                    deleteExpired.Parameters.AddWithValue("@Cutoff", cutoff);
                    var removed = await deleteExpired.ExecuteNonQueryAsync(cancellationToken);

                    if (max > 0)
                    {
                        // MySQL 不允许在 IN 子查询里直接引用被删表，套一层派生表绕开；
                        // LIMIT 用最大无符号数表示"从第 max 条之后全删"
                        using var deleteBeyondMax = new MySqlCommand(
                            @"DELETE FROM ApiResponseIndex WHERE EntryKey IN (
                                  SELECT EntryKey FROM (
                                      SELECT EntryKey FROM ApiResponseIndex
                                      ORDER BY CapturedAt DESC
                                      LIMIT 18446744073709551615 OFFSET @Max
                                  ) AS t
                              )",
                            this.connection,
                            transaction as MySqlTransaction);
                        deleteBeyondMax.Parameters.AddWithValue("@Max", max);
                        removed += await deleteBeyondMax.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await transaction.CommitAsync(cancellationToken);

                    if (removed > 0)
                    {
                        this.logger.LogInformation(
                            "API response index pruned in MySQL: removed {Removed} (cutoff {Cutoff:o}, max {Max})",
                            removed,
                            cutoff,
                            max);
                    }

                    return removed;
                }
                catch
                {
                    await transaction.RollbackAsync(cancellationToken);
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
        /// <para>与索引清理不同，LONGBLOB 置 NULL 会真正释放行外存储，不会像 DELETE + 重新插入那样
        /// 在表空间里留一整块"已删除但未回收"的区域，所以这里不要求 OPTIMIZE TABLE。</para>
        /// <para>UPDATE 的 <c>IN</c> 子查询指向同一张表，MySQL 不允许直接写，套一层派生表绕开。</para>
        /// </remarks>
        /// <param name="options">清理参数.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>清理统计.</returns>
        public async Task<RawDataCleanupResult> ClearRawDataAsync(RawDataCleanupOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);

            var stopwatch = Stopwatch.StartNew();
            var result = new RawDataCleanupResult { DryRun = options.DryRun };
            var cutoff = options.CutoffUtc?.ToUniversalTime() ?? (DateTime?)null;

            // 不限条数时用 MySQL 的最大无符号数，而不是把 long.MaxValue 当参数绑进 LIMIT
            var limitSql = options.MaxRecords > 0 ? "@Limit" : "18446744073709551615";

            await this.AcquireAsync(cancellationToken);
            try
            {
                using (var eligibleCommand = new MySqlCommand(
                    @"SELECT COUNT(*) FROM CrawlResults
                      WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)",
                    this.connection))
                {
                    eligibleCommand.Parameters.AddWithValue("@Cutoff", (object?)cutoff ?? DBNull.Value);
                    result.Eligible = Convert.ToInt64(await eligibleCommand.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
                }

                using (var selectedCommand = new MySqlCommand(
                    @"SELECT COUNT(*), COALESCE(SUM(L), 0) FROM (
                          SELECT OCTET_LENGTH(RawData) AS L FROM CrawlResults
                          WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)
                          ORDER BY ProcessedAt ASC
                          LIMIT " + limitSql + @"
                      ) AS t",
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

                using (var scannedCommand = new MySqlCommand(
                    "SELECT COUNT(*) FROM CrawlResults",
                    this.connection))
                {
                    // 口径与文件后端一致：全部记录数，不加 RawData 条件
                    result.Scanned = Convert.ToInt64(await scannedCommand.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
                }

                // 明细：与 update 相同的筛选与排序，只多一个 LIMIT；dry-run 也照查
                result.AffectedUrls = await this.LoadAffectedUrlsAsync(cutoff, options.MaxRecords, cancellationToken).ConfigureAwait(false);

                if (options.DryRun || result.Selected == 0)
                {
                    return result;
                }

                using var transaction = await this.connection.BeginTransactionAsync(cancellationToken);
                try
                {
                    using var updateCommand = new MySqlCommand(
                        @"UPDATE CrawlResults SET RawData = NULL
                          WHERE Url IN (
                              SELECT Url FROM (
                                  SELECT Url FROM CrawlResults
                                  WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)
                                  ORDER BY ProcessedAt ASC
                                  LIMIT " + limitSql + @"
                              ) AS t
                          )",
                        this.connection,
                        transaction as MySqlTransaction);
                    updateCommand.Parameters.AddWithValue("@Cutoff", (object?)cutoff ?? DBNull.Value);
                    if (options.MaxRecords > 0)
                    {
                        updateCommand.Parameters.AddWithValue("@Limit", options.MaxRecords);
                    }
                    result.Cleared = await updateCommand.ExecuteNonQueryAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                catch
                {
                    await transaction.RollbackAsync(cancellationToken);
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
                    "Raw data cleanup in MySQL: eligible {Eligible}, selected {Selected}, cleared {Cleared}, remaining {Remaining}, ~{Bytes} bytes, dryRun={DryRun}",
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
        /// <param name="cutoff">时间上限.</param>
        /// <param name="maxRecords">条数上限；小于等于 0 表示不限.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>地址明细.</returns>
        private async Task<IReadOnlyList<string>> LoadAffectedUrlsAsync(
            DateTime? cutoff,
            int maxRecords,
            CancellationToken cancellationToken)
        {
            var detailLimit = Math.Min(maxRecords > 0 ? maxRecords : RawDataCleanupResult.MaxAffectedUrls, RawDataCleanupResult.MaxAffectedUrls);
            using var command = new MySqlCommand(
                @"SELECT Url FROM CrawlResults
                  WHERE RawData IS NOT NULL AND (@Cutoff IS NULL OR ProcessedAt < @Cutoff)
                  ORDER BY ProcessedAt ASC
                  LIMIT @DetailLimit",
                this.connection);
            command.Parameters.AddWithValue("@Cutoff", (object?)cutoff ?? DBNull.Value);
            command.Parameters.AddWithValue("@DetailLimit", detailLimit);

            var urls = new List<string>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                urls.Add(reader.GetString(0));
            }

            return urls;
        }

        /// <summary>
        /// 生成索引主键：（页面地址 + 接口地址）的 SHA256 十六进制.
        /// </summary>
        /// <param name="pageUrl">页面地址.</param>
        /// <param name="apiUrl">接口地址.</param>
        /// <returns>64 位十六进制字符串.</returns>
        private static string BuildApiIndexKey(string pageUrl, string apiUrl)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(pageUrl + "\u001f" + apiUrl));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        /// <summary>
        /// 转义 LIKE 通配符（转义符为 !）.
        /// </summary>
        /// <param name="value">原始关键字.</param>
        /// <returns>转义后的关键字.</returns>
        private static string EscapeLike(string value)
        {
            return value.Replace("!", "!!", StringComparison.Ordinal)
                .Replace("%", "!%", StringComparison.Ordinal)
                .Replace("_", "!_", StringComparison.Ordinal);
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
                IsTruncated = !reader.IsDBNull(5) && Convert.ToBoolean(reader.GetValue(5), CultureInfo.InvariantCulture),
                BodySnippet = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                CapturedAt = reader.IsDBNull(7)
                    ? DateTime.MinValue
                    : DateTime.SpecifyKind(Convert.ToDateTime(reader.GetValue(7), CultureInfo.InvariantCulture), DateTimeKind.Utc),
            };
        }

        /// <summary>
        /// 异步获取指定域名的爬取结果.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="limit">最大返回数量，默认值为100.</param>
        /// <returns>爬取结果列表.</returns>
        public async Task<IEnumerable<CrawlResult>> GetByDomainAsync(string domain, int limit = 100)
        {
            // MySqlConnection 上同时只能有一个打开的 DataReader，
            // 读接口必须和批量写入共用一把锁，否则爬取进行中查列表会报
            // "There is already an open DataReader associated with this Connection"
            return await this.WithLockAsync<IEnumerable<CrawlResult>>(async () =>
            {
                var results = new List<CrawlResult>();
                var command = new MySqlCommand(
                    "SELECT * FROM CrawlResults WHERE Url LIKE @Domain LIMIT @Limit",
                    this.connection);
                command.Parameters.AddWithValue("@Domain", $"%{domain}%");
                command.Parameters.AddWithValue("@Limit", limit);

                using var reader = (MySqlDataReader)await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var result = MapCrawlResult(reader);
                    results.Add(result);
                }

                return results;
            });
        }

        /// <summary>
        /// 异步获取指定URL的爬取结果.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>爬取结果.</returns>
        public async Task<CrawlResult?> GetByUrlAsync(string url)
        {
            return await this.WithLockAsync(async () =>
            {
                var command = new MySqlCommand("SELECT * FROM CrawlResults WHERE Url = @Url", this.connection);
                command.Parameters.AddWithValue("@Url", url);

                using var reader = (MySqlDataReader)await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return MapCrawlResult(reader);
                }

                return null;
            });
        }

        /// <summary>
        /// 异步获取总记录数.
        /// </summary>
        /// <returns>总记录数.</returns>
        public async Task<long> GetTotalCountAsync()
        {
            return await this.WithLockAsync(async () =>
            {
                var command = new MySqlCommand(
                    "SELECT COUNT(*) FROM CrawlResults",
                    this.connection);

                return (long)(await command.ExecuteScalarAsync() ?? 0);
            });
        }

        /// <summary>
        /// 异步删除指定URL的爬取结果.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>已完成任务.</returns>
        public async Task<bool> DeleteAsync(string url)
        {
            return await this.WithLockAsync(async () =>
            {
                using var transaction = await this.connection.BeginTransactionAsync();

                try
                {
                    // 删除关联数据
                    var deleteLinksCommand = new MySqlCommand("DELETE FROM Links WHERE SourceUrl = @Url OR TargetUrl = @Url", this.connection, transaction as MySqlTransaction);
                    deleteLinksCommand.Parameters.AddWithValue("@Url", url);
                    await deleteLinksCommand.ExecuteNonQueryAsync();

                    var deleteExtractedDataCommand = new MySqlCommand("DELETE FROM ExtractedData WHERE Url = @Url", this.connection, transaction as MySqlTransaction);
                    deleteExtractedDataCommand.Parameters.AddWithValue("@Url", url);
                    await deleteExtractedDataCommand.ExecuteNonQueryAsync();

                    var deleteImagesCommand = new MySqlCommand("DELETE FROM Images WHERE Url = @Url", this.connection, transaction as MySqlTransaction);
                    deleteImagesCommand.Parameters.AddWithValue("@Url", url);
                    await deleteImagesCommand.ExecuteNonQueryAsync();

                    var deleteUrlStatesCommand = new MySqlCommand("DELETE FROM UrlStates WHERE Url = @Url", this.connection, transaction as MySqlTransaction);
                    deleteUrlStatesCommand.Parameters.AddWithValue("@Url", url);
                    await deleteUrlStatesCommand.ExecuteNonQueryAsync();

                    var deleteApiIndexCommand = new MySqlCommand("DELETE FROM ApiResponseIndex WHERE PageUrl = @Url", this.connection, transaction as MySqlTransaction);
                    deleteApiIndexCommand.Parameters.AddWithValue("@Url", url);
                    await deleteApiIndexCommand.ExecuteNonQueryAsync();

                    // 删除主数据
                    var deleteCrawlResultCommand = new MySqlCommand("DELETE FROM CrawlResults WHERE Url = @Url", this.connection, transaction as MySqlTransaction);
                    deleteCrawlResultCommand.Parameters.AddWithValue("@Url", url);
                    var rowsAffected = await deleteCrawlResultCommand.ExecuteNonQueryAsync();

                    await transaction.CommitAsync();
                    return rowsAffected > 0;
                }
                catch (Exception ex)
                {
                    await transaction.RollbackAsync();
                    this.logger.LogError(ex, "Failed to delete crawl result for URL: {Url}", url);
                    return false;
                }
            });
        }

        /// <summary>
        /// 异步获取爬取统计信息.
        /// </summary>
        /// <returns>爬取统计信息.</returns>
        public async Task<CrawlStatistics> GetStatisticsAsync()
        {
            return await this.WithLockAsync(async () =>
            {
                var statistics = new CrawlStatistics();

                // 获取总记录数
                var totalCountCommand = new MySqlCommand("SELECT COUNT(*) FROM CrawlResults", this.connection);
                statistics.TotalUrlsProcessed = Convert.ToInt32(await totalCountCommand.ExecuteScalarAsync());

                // 获取成功记录数
                var successCountCommand = new MySqlCommand("SELECT COUNT(*) FROM CrawlResults WHERE IsSuccess = 1", this.connection);
                statistics.SuccessCount = Convert.ToInt32(await successCountCommand.ExecuteScalarAsync());

                // 获取失败记录数
                var errorCountCommand = new MySqlCommand("SELECT COUNT(*) FROM CrawlResults WHERE IsSuccess = 0", this.connection);
                statistics.ErrorCount = Convert.ToInt32(await errorCountCommand.ExecuteScalarAsync());

                // 获取平均下载时间
                var avgDownloadTimeCommand = new MySqlCommand("SELECT AVG(DownloadTimeMs) FROM CrawlResults WHERE DownloadTimeMs > 0", this.connection);
                var avgDownloadTime = await avgDownloadTimeCommand.ExecuteScalarAsync();
                if (avgDownloadTime != DBNull.Value)
                {
                    statistics.AverageDownloadTimeMs = Convert.ToDouble(avgDownloadTime);
                }

                return statistics;
            });
        }

        /// <summary>
        /// 异步清除所有数据.
        /// </summary>
        /// <returns>已完成任务.</returns>
        public async Task ClearAllAsync()
        {
            // TRUNCATE 在存在外键引用的表上会直接报错（Cannot truncate a table referenced in a foreign key constraint），
            // 而且它是隐式提交、不能回滚。这里改为按子表→父表顺序 DELETE，整体可回滚。
            await this.AcquireAsync();
            using var transaction = await this.connection.BeginTransactionAsync();

            try
            {
                var tables = new[] { "ApiResponseIndex", "Metadata", "Images", "Links", "ExtractedData", "UrlStates", "CrawlResults", "CrawlStates" };
                foreach (var table in tables)
                {
                    using var command = new MySqlCommand($"DELETE FROM `{table}`", this.connection, transaction as MySqlTransaction);
                    await command.ExecuteNonQueryAsync();
                }

                await transaction.CommitAsync();
                this.logger.LogInformation("Cleared all data from MySQL storage");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                this.logger.LogError(ex, "Failed to clear all data");
                throw;
            }
            finally
            {
                this.dbLock.Release();
            }
        }

        /// <summary>
        /// 异步备份数据：每张表导出为 JSONL（一行一条记录）并写 manifest.
        /// </summary>
        /// <param name="backupPath">备份目录（不存在会自动创建）.</param>
        /// <returns>已完成任务.</returns>
        /// <remarks>
        /// 用驱动直接导出，不依赖 mysqldump（CI 容器里通常没有该客户端）。
        /// 每张表导出后核对"已写行数 == COUNT(*)"，对不上抛异常，不会产出半个备份还报成功。
        /// BLOB 列按 Base64 写入，读回时可原样还原。
        /// </remarks>
        public async Task BackupAsync(string backupPath)
        {
            if (string.IsNullOrWhiteSpace(backupPath))
            {
                throw new ArgumentException("备份路径不能为空", nameof(backupPath));
            }

            Directory.CreateDirectory(backupPath);

            var tables = new[] { "CrawlResults", "CrawlStates", "UrlStates", "ExtractedData", "Links", "Images", "Metadata", "ApiResponseIndex" };
            var entries = new List<object>();

            await this.AcquireAsync();
            try
            {
                foreach (var table in tables)
                {
                    long expected;
                    using (var countCommand = new MySqlCommand($"SELECT COUNT(*) FROM `{table}`", this.connection))
                    {
                        expected = Convert.ToInt64(await countCommand.ExecuteScalarAsync());
                    }

                    var filePath = Path.Combine(backupPath, table + ".jsonl");
                    long written = 0;

                    using (var command = new MySqlCommand($"SELECT * FROM `{table}`", this.connection))
                    using (var reader = await command.ExecuteReaderAsync())
                    await using (var writer = new StreamWriter(filePath, append: false, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                    {
                        while (await reader.ReadAsync())
                        {
                            var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
                            for (var i = 0; i < reader.FieldCount; i++)
                            {
                                row[reader.GetName(i)] = ToJsonValue(reader.GetValue(i));
                            }

                            await writer.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(row));
                            written++;
                        }
                    }

                    if (written != expected)
                    {
                        throw new InvalidOperationException(
                            $"MySQL 备份不完整：表 {table} 应有 {expected} 行，实际导出 {written} 行（{filePath}）");
                    }

                    entries.Add(new { table, rows = written, file = Path.GetFileName(filePath) });
                    this.logger.LogInformation("MySQL 备份表 {Table}：{Rows} 行", table, written);
                }
            }
            finally
            {
                this.dbLock.Release();
            }

            var manifest = new
            {
                createdAtUtc = DateTime.UtcNow,
                tables = entries,
            };

            await File.WriteAllTextAsync(
                Path.Combine(backupPath, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(manifest, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        /// <summary>
        /// 异步列出所有被记录引用过的内容块路径（供 blob 垃圾回收比对）.
        /// </summary>
        /// <returns>去重后的相对路径集合.</returns>
        public async Task<IReadOnlyCollection<string>> GetReferencedContentFilesAsync()
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await this.AcquireAsync();
            try
            {
                using var command = new MySqlCommand(
                    "SELECT DISTINCT ContentFile FROM CrawlResults WHERE ContentFile IS NOT NULL AND ContentFile <> ''",
                    this.connection);
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    referenced.Add(reader.GetString(0));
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

            await this.AcquireAsync();
            try
            {
                using var command = new MySqlCommand(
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
                    results.Add(MapCrawlResult((MySqlDataReader)reader));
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

            await this.AcquireAsync();
            try
            {
                using (var totalCommand = new MySqlCommand("SELECT COUNT(*) FROM CrawlResults", this.connection))
                {
                    total = Convert.ToInt64(await totalCommand.ExecuteScalarAsync() ?? 0L);
                }

                using var command = new MySqlCommand(
                    @"SELECT StatusCode, COUNT(*) FROM CrawlResults
                      WHERE IsSuccess = 0
                      GROUP BY StatusCode",
                    this.connection);
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var statusCode = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                    var count = reader.GetInt32(1);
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
        /// 把数据库值转成可 JSON 序列化的形式.
        /// </summary>
        /// <param name="value">数据库原始值.</param>
        /// <returns>JSON 友好值.</returns>
        private static object? ToJsonValue(object value)
        {
            return value switch
            {
                DBNull => null,
                byte[] bytes => Convert.ToBase64String(bytes),
                DateTime dateTime => dateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                _ => value,
            };
        }

        /// <summary>
        /// 异步保存爬取统计信息.
        /// </summary>
        /// <param name="statistics">爬取统计信息.</param>
        /// <returns>任务. 完成时表示统计信息已保存.</returns>
        public async Task SaveStatisticsAsync(CrawlStatistics statistics)
        {
            await this.WithLockAsync<object?>(async () =>
            {
                try
                {
                    // 使用CrawlStates表来存储统计信息，保持与现有架构的一致性
                    var command = new MySqlCommand(
                        @"INSERT INTO CrawlStates 
                          (JobId, StartTime, EndTime, TotalUrlsDiscovered, TotalUrlsProcessed, TotalErrors, Statistics, Status, Configuration)
                          VALUES (@JobId, @StartTime, @EndTime, @TotalUrlsDiscovered, @TotalUrlsProcessed, @TotalErrors, @Statistics, @Status, @Configuration)
                          ON DUPLICATE KEY UPDATE
                          StartTime = VALUES(StartTime),
                          EndTime = VALUES(EndTime),
                          TotalUrlsDiscovered = VALUES(TotalUrlsDiscovered),
                          TotalUrlsProcessed = VALUES(TotalUrlsProcessed),
                          TotalErrors = VALUES(TotalErrors),
                          Statistics = VALUES(Statistics),
                          Status = VALUES(Status),
                          Configuration = VALUES(Configuration)",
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
                    this.logger.LogDebug("Statistics saved to MySQL for job: {JobId}", jobId);
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to save statistics to MySQL");
                    throw;
                }

                return null;
            });
        }

        /// <summary>
        /// 异步保存爬取状态.
        /// </summary>
        /// <param name="state">爬取状态.</param>
        /// <returns>已完成任务.</returns>
        public async Task SaveCrawlStateAsync(CrawlState state)
        {
            await this.WithLockAsync<object?>(async () =>
            {
                var command = new MySqlCommand(
                    @"INSERT INTO CrawlStates 
                      (JobId, StartTime, EndTime, TotalUrlsDiscovered, TotalUrlsProcessed, TotalErrors, Statistics, Status, Configuration)
                      VALUES (@JobId, @StartTime, @EndTime, @TotalUrlsDiscovered, @TotalUrlsProcessed, @TotalErrors, @Statistics, @Status, @Configuration)
                      ON DUPLICATE KEY UPDATE
                      StartTime = VALUES(StartTime),
                      EndTime = VALUES(EndTime),
                      TotalUrlsDiscovered = VALUES(TotalUrlsDiscovered),
                      TotalUrlsProcessed = VALUES(TotalUrlsProcessed),
                      TotalErrors = VALUES(TotalErrors),
                      Statistics = VALUES(Statistics),
                      Status = VALUES(Status),
                      Configuration = VALUES(Configuration)",
                    this.connection);

                command.Parameters.AddWithValue("@JobId", state.JobId);
                command.Parameters.AddWithValue("@StartTime", state.StartTime);
                command.Parameters.AddWithValue("@EndTime", state.EndTime.HasValue ? (object)state.EndTime.Value : DBNull.Value);
                command.Parameters.AddWithValue("@TotalUrlsDiscovered", state.TotalUrlsDiscovered);
                command.Parameters.AddWithValue("@TotalUrlsProcessed", state.TotalUrlsProcessed);
                command.Parameters.AddWithValue("@TotalErrors", state.TotalErrors);
                command.Parameters.AddWithValue("@Statistics", JsonConvert.SerializeObject(state.Statistics));
                command.Parameters.AddWithValue("@Status", (int)state.Status);
                command.Parameters.AddWithValue("@Configuration", JsonConvert.SerializeObject(state.Configuration));

                await command.ExecuteNonQueryAsync();
                return null;
            });
        }

        /// <summary>
        /// 异步获取指定作业ID的爬取状态.
        /// </summary>
        /// <param name="jobId">作业ID.</param>
        /// <returns>爬取状态.</returns>
        public async Task<CrawlState?> GetCrawlStateAsync(string? jobId)
        {
            if (string.IsNullOrEmpty(jobId))
            {
                return null;
            }

            return await this.WithLockAsync(async () =>
            {
                var command = new MySqlCommand(
                    "SELECT * FROM CrawlStates WHERE JobId = @JobId",
                    this.connection);
                command.Parameters.AddWithValue("@JobId", jobId);

                using var reader = (MySqlDataReader)await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return new CrawlState
                    {
                        JobId = reader.GetString("JobId"),
                        StartTime = reader.GetDateTime("StartTime"),
                        EndTime = reader.IsDBNull("EndTime") ? null : reader.GetDateTime("EndTime"),
                        TotalUrlsDiscovered = reader.GetInt32("TotalUrlsDiscovered"),
                        TotalUrlsProcessed = reader.GetInt32("TotalUrlsProcessed"),
                        TotalErrors = reader.GetInt32("TotalErrors"),
                        Statistics = JsonConvert.DeserializeObject<CrawlStatistics>(reader.GetString("Statistics")),
                        Status = (CrawlerStatus)reader.GetInt32("Status"),
                        Configuration = JsonConvert.DeserializeObject<object>(reader.GetString("Configuration")) ?? new(),
                    };
                }

                return null;
            });
        }

        /// <summary>
        /// 异步保存URL状态.
        /// </summary>
        /// <param name="state">URL状态.</param>
        /// <returns>已完成任务.</returns>
        public async Task SaveUrlStateAsync(UrlState state)
        {
            if (state.Url.Length > MaxIndexedUrlLength)
            {
                this.logger.LogWarning(
                    "Skip persisting URL state longer than {MaxLength} chars ({ActualLength}): {Url}",
                    MaxIndexedUrlLength,
                    state.Url.Length,
                    state.Url);
                return;
            }

            // 与批量写入共用同一把锁：MySqlConnection 非线程安全，单条写入也不能与批处理并发
            await this.AcquireAsync();
            try
            {
            var command = new MySqlCommand(
                @"INSERT INTO UrlStates 
                  (Url, DiscoveredAt, ProcessedAt, StatusCode, ContentLength, ContentType, DownloadTimeMs, ErrorMessage, RetryCount)
                  VALUES (@Url, @DiscoveredAt, @ProcessedAt, @StatusCode, @ContentLength, @ContentType, @DownloadTimeMs, @ErrorMessage, @RetryCount)
                  ON DUPLICATE KEY UPDATE
                  DiscoveredAt = VALUES(DiscoveredAt),
                  ProcessedAt = VALUES(ProcessedAt),
                  StatusCode = VALUES(StatusCode),
                  ContentLength = VALUES(ContentLength),
                  ContentType = VALUES(ContentType),
                  DownloadTimeMs = VALUES(DownloadTimeMs),
                  ErrorMessage = VALUES(ErrorMessage),
                  RetryCount = VALUES(RetryCount)",
                this.connection);

            command.Parameters.AddWithValue("@Url", state.Url);
            command.Parameters.AddWithValue("@DiscoveredAt", state.DiscoveredAt);
            command.Parameters.AddWithValue("@ProcessedAt", state.ProcessedAt.HasValue ? (object)state.ProcessedAt.Value : DBNull.Value);
            command.Parameters.AddWithValue("@StatusCode", state.StatusCode);
            command.Parameters.AddWithValue("@ContentLength", state.ContentLength);
            command.Parameters.AddWithValue("@ContentType", string.IsNullOrEmpty(state.ContentType) ? DBNull.Value : (object)state.ContentType);
            command.Parameters.AddWithValue("@DownloadTimeMs", state.DownloadTime.TotalMilliseconds);
            command.Parameters.AddWithValue("@ErrorMessage", string.IsNullOrEmpty(state.ErrorMessage) ? DBNull.Value : (object)state.ErrorMessage);
            command.Parameters.AddWithValue("@RetryCount", state.RetryCount);

            await command.ExecuteNonQueryAsync();
            }
            finally
            {
                this.dbLock.Release();
            }
        }

        /// <summary>
        /// 异步获取指定URL的URL状态.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>URL状态.</returns>
        public async Task<UrlState?> GetUrlStateAsync(string url)
        {
            return await this.WithLockAsync(async () =>
            {
                var command = new MySqlCommand(
                    "SELECT * FROM UrlStates WHERE Url = @Url",
                    this.connection);
                command.Parameters.AddWithValue("@Url", url);

                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return new UrlState
                    {
                        Url = reader.GetString("Url"),
                        DiscoveredAt = reader.GetDateTime("DiscoveredAt"),
                        ProcessedAt = reader.IsDBNull("ProcessedAt") ? null : reader.GetDateTime("ProcessedAt"),
                        StatusCode = reader.GetInt32("StatusCode"),
                        ContentLength = reader.GetInt64("ContentLength"),
                        ContentType = reader.IsDBNull("ContentType") ? string.Empty : reader.GetString("ContentType"),
                        // DownloadTimeMs 列是 BIGINT，按 Int32 读在超过 24 天的毫秒值上会抛 InvalidCastException
                        DownloadTime = TimeSpan.FromMilliseconds(Convert.ToInt64(reader.GetValue("DownloadTimeMs"), CultureInfo.InvariantCulture)),
                        ErrorMessage = reader.IsDBNull("ErrorMessage") ? string.Empty : reader.GetString("ErrorMessage"),
                        RetryCount = reader.GetInt32("RetryCount"),
                    };
                }

                return null;
            });
        }

        /// <summary>
        /// 关闭数据库连接.
        /// </summary>
        /// <returns>任务.</returns>
        public async Task ShutdownAsync()
        {
            // 关闭连接也要排队：否则会打断正在执行的批量写入或查询
            await this.dbLock.WaitAsync();
            try
            {
                if (this.connection.State == ConnectionState.Open)
                {
                    await this.connection.CloseAsync();
                    this.initialized = false;
                    this.logger.LogInformation("MySQL storage shutdown");
                }
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to shutdown MySQL storage");
            }
            finally
            {
                this.dbLock.Release();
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
        /// 释放资源.
        /// </summary>
        /// <param name="disposing">是否正在释放.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!this.disposed)
            {
                if (disposing)
                {
                    this.connection.Dispose();
                }

                this.disposed = true;
            }
        }

        /// <summary>
        /// 将DataReader映射到CrawlResult对象.
        /// </summary>
        /// <param name="reader">DataReader.</param>
        /// <returns>CrawlResult对象.</returns>
        private static CrawlResult MapCrawlResult(MySqlDataReader reader)
        {
            return new CrawlResult
            {
                Request = new CrawlRequest
                {
                    Url = reader.GetString("Url"),
                    Depth = reader.GetInt32("Depth"),
                    Referrer = reader.IsDBNull("Referrer") ? string.Empty : reader.GetString("Referrer"),
                },
                DownloadResult = new DownloadResult
                {
                    // 原来这里漏填 Url：读接口返回的 downloadResult.url 恒为空串，
                    // 而它是 EffectiveUrl 的兜底来源，缺了就等于"没有基准"。
                    Url = reader.GetString("Url"),
                    Content = reader.IsDBNull("Content") ? string.Empty : reader.GetString("Content"),
                    RawData = reader.IsDBNull("RawData") ? [] : (byte[])reader["RawData"],
                    ContentFile = reader.IsDBNull("ContentFile") ? string.Empty : reader.GetString("ContentFile"),
                    ContentSha256 = reader.IsDBNull("ContentSha256") ? string.Empty : reader.GetString("ContentSha256"),
                    ContentLength = reader.IsDBNull("ContentLength") ? 0 : reader.GetInt64("ContentLength"),
                    IsTruncated = !reader.IsDBNull("IsTruncated") && reader.GetBoolean("IsTruncated"),

                    // 补列前写入的历史行这一列为 NULL，按空串处理（消费方走 EffectiveUrl 退回 Url）。
                    FinalUrl = reader.IsDBNull("FinalUrl") ? string.Empty : reader.GetString("FinalUrl"),
                    ContentType = reader.IsDBNull("ContentType") ? string.Empty : reader.GetString("ContentType"),
                    StatusCode = reader.IsDBNull("StatusCode") ? 0 : reader.GetInt32("StatusCode"),
                    DownloadTimeMs = reader.IsDBNull("DownloadTimeMs") ? 0 : reader.GetInt64("DownloadTimeMs"),
                    ErrorMessage = reader.IsDBNull("ErrorMessage") ? string.Empty : reader.GetString("ErrorMessage"),
                    IsSuccess = reader.GetBoolean("IsSuccess"),
                },
                // 之前漏填 ParseResult：标题和正文写进了库却读不回来，读接口永远返回空标题/空正文
                ParseResult = new ParseResult
                {
                    Title = reader.IsDBNull("Title") ? string.Empty : reader.GetString("Title"),
                    TextContent = reader.IsDBNull("TextContent") ? string.Empty : reader.GetString("TextContent"),
                },
                ProcessedAt = reader.GetDateTime("ProcessedAt"),
            };
        }

        /// <summary>
        /// 创建数据库表.
        /// </summary>
        /// <returns>任务. 完成时表示数据库表已创建.</returns>
        private async Task CreateTablesAsync()
        {
            // 主键/唯一键列统一用 VARCHAR(768)：utf8mb4 下 768*4=3072 字节，正好是 InnoDB 索引长度上限。
            // 原来写 VARCHAR(2048)（8192 字节），MySQL 8 会直接报 "Specified key was too long"，建表全部失败。
            var commands = new[]
            {
                // CrawlResults 表 - 存储爬取结果
                @"CREATE TABLE IF NOT EXISTS CrawlResults (
                    Id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    Url VARCHAR(768) UNIQUE NOT NULL,
                    Content LONGTEXT,
                    RawData LONGBLOB,
                    ContentType VARCHAR(255),
                    StatusCode INT,
                    DownloadTimeMs BIGINT,
                    ProcessedAt DATETIME DEFAULT CURRENT_TIMESTAMP,
                    Depth INT DEFAULT 0,
                    Referrer VARCHAR(2048),
                    Title VARCHAR(1024),
                    TextContent LONGTEXT,
                    ErrorMessage TEXT,
                    IsSuccess BOOLEAN DEFAULT TRUE,
                    ContentFile VARCHAR(1024),
                    ContentSha256 VARCHAR(64),
                    ContentLength BIGINT DEFAULT 0,
                    IsTruncated BOOLEAN DEFAULT FALSE,
                    FinalUrl VARCHAR(2048) NULL
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",

                // CrawlStates 表 - 存储爬虫状态
                @"CREATE TABLE IF NOT EXISTS CrawlStates (
                    JobId VARCHAR(100) PRIMARY KEY,
                    StartTime DATETIME NOT NULL,
                    EndTime DATETIME,
                    TotalUrlsDiscovered INT DEFAULT 0,
                    TotalUrlsProcessed INT DEFAULT 0,
                    TotalErrors INT DEFAULT 0,
                    Statistics TEXT,
                    Status INT NOT NULL,
                    Configuration TEXT
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",

                // UrlStates 表 - 存储URL状态
                @"CREATE TABLE IF NOT EXISTS UrlStates (
                    Url VARCHAR(768) PRIMARY KEY,
                    DiscoveredAt DATETIME NOT NULL,
                    ProcessedAt DATETIME,
                    StatusCode INT,
                    ContentLength BIGINT,
                    ContentType VARCHAR(255),
                    DownloadTimeMs BIGINT,
                    ErrorMessage TEXT,
                    RetryCount INT DEFAULT 0
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",

                // ExtractedData 表 - 存储提取的数据（外键列类型必须与被引用列完全一致）
                @"CREATE TABLE IF NOT EXISTS ExtractedData (
                    Id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    Url VARCHAR(768) NOT NULL,
                    DataKey VARCHAR(255) NOT NULL,
                    DataValue TEXT,
                    DataType VARCHAR(100),
                    FOREIGN KEY (Url) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",

                // Links 表 - 存储链接关系
                @"CREATE TABLE IF NOT EXISTS Links (
                    Id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    SourceUrl VARCHAR(768) NOT NULL,
                    TargetUrl VARCHAR(2048) NOT NULL,
                    LinkText TEXT,
                    FOREIGN KEY (SourceUrl) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",

                // Images 表 - 存储图片信息
                @"CREATE TABLE IF NOT EXISTS Images (
                    Id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    Url VARCHAR(768) NOT NULL,
                    ImageUrl VARCHAR(2048) NOT NULL,
                    AltText TEXT,
                    FOREIGN KEY (Url) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",

                // Metadata 表 - 存储自定义元数据
                @"CREATE TABLE IF NOT EXISTS Metadata (
                    Id BIGINT AUTO_INCREMENT PRIMARY KEY,
                    Url VARCHAR(768) NOT NULL,
                    MetaKey VARCHAR(255) NOT NULL,
                    MetaValue TEXT,
                    FOREIGN KEY (Url) REFERENCES CrawlResults (Url) ON DELETE CASCADE
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",

                // ApiResponseIndex 表 - 后台接口捕获的跨页索引.
                // 主键用 EntryKey（PageUrl + ApiUrl 的 SHA256 十六进制）：
                // 两个 VARCHAR(768) 做联合主键是 6144 字节，超过 InnoDB 3072 字节的索引上限，建表会直接失败.
                @"CREATE TABLE IF NOT EXISTS ApiResponseIndex (
                    EntryKey CHAR(64) NOT NULL,
                    PageUrl VARCHAR(768) NOT NULL,
                    ApiUrl VARCHAR(768) NOT NULL,
                    PageHost VARCHAR(255),
                    StatusCode INT,
                    ContentType VARCHAR(255),
                    OriginalLength INT,
                    IsTruncated BOOLEAN DEFAULT FALSE,
                    BodySnippet VARCHAR(600),
                    CapturedAt DATETIME(6) NOT NULL,
                    PRIMARY KEY (EntryKey),
                    KEY IX_ApiResponseIndex_CapturedAt (CapturedAt),
                    KEY IX_ApiResponseIndex_PageHost (PageHost)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4",
            };

            var failures = new List<string>();
            foreach (var commandText in commands)
            {
                try
                {
                    using var command = new MySqlCommand(commandText, this.connection);
                    await command.ExecuteNonQueryAsync();
                }
                catch (Exception ex)
                {
                    // 建表失败必须暴露：以前只打一条 Warning，调用方以为初始化成功，实际库里一张表都没有
                    var table = ExtractTableName(commandText);
                    failures.Add($"{table}: {ex.Message}");
                    this.logger.LogError(ex, "Failed to create table {Table}", table);
                }
            }

            if (failures.Count > 0)
            {
                throw new InvalidOperationException(
                    $"MySQL 建表失败（{failures.Count}/{commands.Length}）：{string.Join(" | ", failures)}");
            }

            await this.CreateIndexesAsync();
        }

        /// <summary>
        /// 为已存在的旧库补列（CREATE TABLE IF NOT EXISTS 不会改动已有表）.
        /// </summary>
        /// <returns>任务.</returns>
        private async Task EnsureCrawlResultColumnsAsync()
        {
            var additions = new (string Name, string Ddl)[]
            {
                ("ContentFile", "ALTER TABLE CrawlResults ADD COLUMN ContentFile VARCHAR(1024) NULL"),
                ("ContentSha256", "ALTER TABLE CrawlResults ADD COLUMN ContentSha256 VARCHAR(64) NULL"),
                ("ContentLength", "ALTER TABLE CrawlResults ADD COLUMN ContentLength BIGINT NOT NULL DEFAULT 0"),
                ("IsTruncated", "ALTER TABLE CrawlResults ADD COLUMN IsTruncated BOOLEAN NOT NULL DEFAULT FALSE"),

                // 旧库补这一列后，历史行 FinalUrl 为 NULL —— 读侧按空串处理，
                // 消费方走 EffectiveUrl（空则退回 Url），行为与补列前一致。
                // VARCHAR(2048)：与 Referrer 同宽，足够放下常见跳转链的最终地址。
                ("FinalUrl", "ALTER TABLE CrawlResults ADD COLUMN FinalUrl VARCHAR(2048) NULL"),
            };

            foreach (var (name, ddl) in additions)
            {
                using var check = new MySqlCommand(
                    @"SELECT COUNT(*) FROM information_schema.COLUMNS
                      WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'CrawlResults' AND COLUMN_NAME = @name",
                    this.connection);
                check.Parameters.AddWithValue("@name", name);

                var exists = Convert.ToInt64(await check.ExecuteScalarAsync()) > 0;
                if (exists)
                {
                    continue;
                }

                using var alter = new MySqlCommand(ddl, this.connection);
                await alter.ExecuteNonQueryAsync();
                this.logger.LogInformation("MySQL 旧库补列：CrawlResults.{Column}", name);
            }
        }

        /// <summary>
        /// 把 ExtractedData.DataValue 升级成 LONGTEXT（旧库是 TEXT，64KB）.
        /// </summary>
        /// <remarks>
        /// 复杂值改成存 JSON 之后，<c>apiResponses</c> 很容易超过 64KB（默认最多 20 条、每条 32KB 响应体），
        /// TEXT 在严格模式下会抛 ERROR 1406，而整批写入在一个事务里，一条超长就会把同批全部回滚.
        /// </remarks>
        /// <returns>任务.</returns>
        private async Task EnsureExtractedDataColumnsAsync()
        {
            using var check = new MySqlCommand(
                @"SELECT DATA_TYPE FROM information_schema.COLUMNS
                  WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ExtractedData' AND COLUMN_NAME = 'DataValue'",
                this.connection);

            var dataType = Convert.ToString(await check.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            if (string.Equals(dataType, "longtext", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            using var alter = new MySqlCommand("ALTER TABLE ExtractedData MODIFY COLUMN DataValue LONGTEXT", this.connection);
            await alter.ExecuteNonQueryAsync();
            this.logger.LogInformation("MySQL 旧库升级：ExtractedData.DataValue {From} -> LONGTEXT", dataType);
        }

        /// <summary>
        /// 从建表语句里取出表名，仅用于报错信息.
        /// </summary>
        /// <param name="commandText">建表语句.</param>
        /// <returns>表名.</returns>
        private static string ExtractTableName(string commandText)
        {
            const string marker = "CREATE TABLE IF NOT EXISTS ";
            var start = commandText.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return "unknown";
            }

            start += marker.Length;
            var end = commandText.IndexOfAny([' ', '(', '\r', '\n'], start);
            return end < 0 ? commandText[start..] : commandText[start..end];
        }

        /// <summary>
        /// 把字符串裁剪到列宽以内，避免严格模式下 ERROR 1406 打断整批写入.
        /// </summary>
        /// <param name="value">原值.</param>
        /// <param name="maxLength">列的最大字符数.</param>
        /// <returns>裁剪后的值，null 原样返回.</returns>
        private static string? Truncate(string? value, int maxLength)
        {
            return value == null || value.Length <= maxLength ? value : value[..maxLength];
        }

        /// <summary>
        /// 创建数据库索引.
        /// </summary>
        /// <returns>任务. 完成时表示数据库索引已创建.</returns>
        private async Task CreateIndexesAsync()
        {
            // MySQL 不支持 CREATE INDEX IF NOT EXISTS（那是 MariaDB 语法），
            // 原来每条都在语法错误里被吞掉，索引一个都没建成。改为先查 information_schema 再建。
            var indexes = new (string Table, string Name, string Columns)[]
            {
                ("CrawlResults", "IX_CrawlResults_ProcessedAt", "ProcessedAt"),
                ("CrawlResults", "IX_CrawlResults_Depth", "Depth"),
                ("CrawlResults", "IX_CrawlResults_StatusCode", "StatusCode"),
                ("UrlStates", "IX_UrlStates_ProcessedAt", "ProcessedAt"),
                ("Links", "IX_Links_SourceUrl", "SourceUrl"),
                ("Links", "IX_Links_TargetUrl", "TargetUrl(255)"),
                ("ExtractedData", "IX_ExtractedData_Url", "Url"),
                ("ExtractedData", "IX_ExtractedData_Key", "DataKey"),
                ("Images", "IX_Images_Url", "Url"),
                ("Metadata", "IX_Metadata_Url", "Url"),
            };

            foreach (var (table, name, columns) in indexes)
            {
                try
                {
                    using var existsCommand = new MySqlCommand(
                        @"SELECT COUNT(*) FROM information_schema.statistics
                          WHERE table_schema = DATABASE() AND table_name = @table AND index_name = @index",
                        this.connection);
                    existsCommand.Parameters.AddWithValue("@table", table);
                    existsCommand.Parameters.AddWithValue("@index", name);
                    var exists = Convert.ToInt64(await existsCommand.ExecuteScalarAsync()) > 0;
                    if (exists)
                    {
                        continue;
                    }

                    using var command = new MySqlCommand($"CREATE INDEX `{name}` ON `{table}`({columns})", this.connection);
                    await command.ExecuteNonQueryAsync();
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to create index {Index} on {Table}", name, table);
                }
            }
        }
    }
}

