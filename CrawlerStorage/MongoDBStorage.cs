// <copyright file="MongoDBStorage.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerStorage
{
    using System;
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerEntity.Enums;
    using CrawlerFramework.CrawlerEntity.Models;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
    using MongoDB.Bson;
    using MongoDB.Bson.Serialization;
    using MongoDB.Bson.Serialization.Conventions;
    using MongoDB.Driver;
    using Newtonsoft.Json;

    /// <summary>
    /// MongoDB 存储实现.
    /// </summary>
    public class MongoDBStorage : IStorageProvider, IMetadataStore, IDisposable
    {
        /// <summary>
        /// MongoDB 客户端.
        /// </summary>
        private readonly MongoClient client;

        /// <summary>
        /// 数据库.
        /// </summary>
        private readonly IMongoDatabase database;

        /// <summary>
        /// 日志记录器.
        /// </summary>
        private readonly ILogger<MongoDBStorage> logger;

        /// <summary>
        /// 连接字符串.
        /// </summary>
        private readonly string connectionString;

        /// <summary>
        /// 数据库名称.
        /// </summary>
        private readonly string databaseName;

        /// <summary>
        /// 是否已释放.
        /// </summary>
        private bool disposed = false;

        // 集合

        /// <summary>
        /// 爬取结果集合.
        /// </summary>
        private IMongoCollection<CrawlResult> crawlResultsCollection = null!;

        /// <summary>
        /// 爬取状态集合.
        /// </summary>
        private IMongoCollection<CrawlState> crawlStatesCollection = null!;

        /// <summary>
        /// URL 状态集合.
        /// </summary>
        private IMongoCollection<UrlState> urlStatesCollection = null!;

        /// <summary>
        /// 提取数据集合.
        /// </summary>
        private IMongoCollection<ExtractedData> extractedDataCollection = null!;

        /// <summary>
        /// 链接集合.
        /// </summary>
        private IMongoCollection<Link> linksCollection = null!;

        /// <summary>
        /// 图片集合.
        /// </summary>
        private IMongoCollection<Image> imagesCollection = null!;

        /// <summary>
        /// Initializes a new instance of the <see cref="MongoDBStorage"/> class.
        /// 构造函数.
        /// </summary>
        /// <param name="connectionString">数据库连接字符串.</param>
        /// <param name="logger">日志记录器.</param>
        public MongoDBStorage(string? connectionString, ILogger<MongoDBStorage>? logger)
        {
            this.connectionString = connectionString ?? "mongodb://localhost:27017";
            this.databaseName = ResolveDatabaseName(this.connectionString);
            this.logger = logger ?? NullLogger<MongoDBStorage>.Instance;

            // 配置MongoDB序列化约定
            ConfigureSerialization();

            // 创建客户端和数据库
            this.client = new MongoClient(this.connectionString);
            this.database = this.client.GetDatabase(this.databaseName);
        }

        /// <summary>
        /// 初始化数据库.
        /// </summary>
        /// <returns>任务.</returns>
        public async Task InitializeAsync()
        {
            try
            {
                // 初始化集合
                this.crawlResultsCollection = this.database.GetCollection<CrawlResult>("crawlResults");
                this.crawlStatesCollection = this.database.GetCollection<CrawlState>("crawlStates");
                this.urlStatesCollection = this.database.GetCollection<UrlState>("urlStates");
                this.extractedDataCollection = this.database.GetCollection<ExtractedData>("extractedData");
                this.linksCollection = this.database.GetCollection<Link>("links");
                this.imagesCollection = this.database.GetCollection<Image>("images");

                // 创建索引
                await this.CreateIndexesAsync();

                this.logger.LogInformation("MongoDB storage initialized with connection string: {ConnectionString}", this.connectionString);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to initialize MongoDB storage");
                throw;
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

            try
            {
                // 每个结果内部按"先删后插"顺序执行：原来删除和插入被塞进同一个 Task.WhenAll 并发跑，
                // 删除可能在插入之后落地，把刚写入的链接/图片/提取数据一起删掉。
                var tasks = results.Select(this.SaveResultAsync).ToList();

                // 等待所有任务完成
                await Task.WhenAll(tasks);
                this.logger.LogDebug("Batch saved {Count} crawl results to MongoDB", results.Count);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to batch save crawl results");
                throw;
            }
        }

        /// <summary>
        /// 保存单个爬取结果：主记录 upsert 之后，按"先删后插"的顺序重建子集合数据.
        /// </summary>
        /// <param name="result">爬取结果.</param>
        /// <returns>任务.</returns>
        private async Task SaveResultAsync(CrawlResult result)
        {
            // 保存主结果
            await this.crawlResultsCollection.ReplaceOneAsync(
                Builders<CrawlResult>.Filter.Eq(cr => cr.Request.Url, result.Request.Url),
                result,
                new ReplaceOptions { IsUpsert = true });

            // 保存提取的数据
            if (result.ParseResult?.ExtractedData != null)
            {
                await this.extractedDataCollection.DeleteManyAsync(ed => ed.Url == result.Request.Url);

                var documents = result.ParseResult.ExtractedData
                    .Select(data => new ExtractedData
                    {
                        Url = result.Request.Url,
                        DataKey = data.Key,
                        DataValue = data.Value?.ToString() ?? string.Empty,
                        DataType = data.Value?.GetType().Name ?? "String",
                    })
                    .ToList();

                if (documents.Count > 0)
                {
                    await this.extractedDataCollection.InsertManyAsync(documents);
                }
            }

            // 保存链接
            if (result.ParseResult?.Links != null)
            {
                await this.linksCollection.DeleteManyAsync(l => l.SourceUrl == result.Request.Url);

                var documents = result.ParseResult.Links
                    .Select(link => new Link
                    {
                        SourceUrl = result.Request.Url,
                        TargetUrl = link,
                        LinkText = string.Empty,
                    })
                    .ToList();

                if (documents.Count > 0)
                {
                    await this.linksCollection.InsertManyAsync(documents);
                }
            }

            // 保存图片
            if (result.ParseResult?.Images != null)
            {
                await this.imagesCollection.DeleteManyAsync(i => i.Url == result.Request.Url);

                var documents = result.ParseResult.Images
                    .Select(imageUrl => new Image
                    {
                        Url = result.Request.Url,
                        ImageUrl = imageUrl,
                        AltText = string.Empty,
                    })
                    .ToList();

                if (documents.Count > 0)
                {
                    await this.imagesCollection.InsertManyAsync(documents);
                }
            }

            // 保存URL状态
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

            await this.urlStatesCollection.ReplaceOneAsync(
                Builders<UrlState>.Filter.Eq(us => us.Url, urlState.Url),
                urlState,
                new ReplaceOptions { IsUpsert = true });
        }

        /// <summary>
        /// 异步获取指定域名的爬取结果.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="limit">最大返回数量，默认值为100.</param>
        /// <returns>爬取结果列表.</returns>
        public async Task<IEnumerable<CrawlResult>> GetByDomainAsync(string domain, int limit = 100)
        {
            // 域名按字面匹配：不转义的话 example.com 里的点会匹配任意字符，特殊字符还会拖慢查询
            var filter = Builders<CrawlResult>.Filter.Regex(
                cr => cr.Request.Url,
                new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(domain), "i"));
            var results = await this.crawlResultsCollection.Find(filter)
                .Limit(limit)
                .ToListAsync();

            return results;
        }

        /// <summary>
        /// 异步获取指定URL的爬取结果.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>爬取结果.</returns>
        public async Task<CrawlResult?> GetByUrlAsync(string url)
        {
            var filter = Builders<CrawlResult>.Filter.Eq(cr => cr.Request.Url, url);
            return await this.crawlResultsCollection.Find(filter).FirstOrDefaultAsync();
        }

        /// <summary>
        /// 异步获取总记录数.
        /// </summary>
        /// <returns>总记录数.</returns>
        public async Task<long> GetTotalCountAsync()
        {
            return await this.crawlResultsCollection.CountDocumentsAsync(FilterDefinition<CrawlResult>.Empty);
        }

        /// <summary>
        /// 异步删除指定URL的爬取结果.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>已完成任务.</returns>
        public async Task<bool> DeleteAsync(string url)
        {
            try
            {
                // 删除所有相关数据
                var tasks = new List<Task<DeleteResult>>
                {
                    this.crawlResultsCollection.DeleteOneAsync(cr => cr.Request.Url == url),
                    this.extractedDataCollection.DeleteManyAsync(ed => ed.Url == url),
                    this.linksCollection.DeleteManyAsync(l => l.SourceUrl == url || l.TargetUrl == url),
                    this.imagesCollection.DeleteManyAsync(i => i.Url == url),
                    this.urlStatesCollection.DeleteOneAsync(us => us.Url == url),
                };

                // 等待所有任务完成
                var results = await Task.WhenAll(tasks);

                // 检查是否有任何文档被删除
                foreach (var result in results)
                {
                    if (result.DeletedCount > 0)
                    {
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to delete crawl result for URL: {Url}", url);
                return false;
            }
        }

        /// <summary>
        /// 异步获取爬取统计信息.
        /// </summary>
        /// <returns>爬取统计信息.</returns>
        public async Task<CrawlStatistics> GetStatisticsAsync()
        {
            var statistics = new CrawlStatistics
            {
                // 获取总记录数
                TotalUrlsProcessed = Convert.ToInt32(await this.crawlResultsCollection.CountDocumentsAsync(FilterDefinition<CrawlResult>.Empty)),
            };

            // 获取成功记录数
            var successFilter = Builders<CrawlResult>.Filter.Eq(cr => cr.DownloadResult.IsSuccess, true);
            statistics.SuccessCount = Convert.ToInt32(await this.crawlResultsCollection.CountDocumentsAsync(successFilter));

            // 获取失败记录数
            var errorFilter = Builders<CrawlResult>.Filter.Eq(cr => cr.DownloadResult.IsSuccess, false);
            statistics.ErrorCount = Convert.ToInt32(await this.crawlResultsCollection.CountDocumentsAsync(errorFilter));

            // 获取平均下载时间
            var aggregateResult = await this.crawlResultsCollection.Aggregate()
                .Match(Builders<CrawlResult>.Filter.Gt(cr => cr.DownloadResult.DownloadTimeMs, 0))
                .Group(new BsonDocument
                {
                    { "_id", BsonNull.Value },
                    { "avgDownloadTime", new BsonDocument("$avg", "$downloadResult.downloadTimeMs") },
                })
                .FirstOrDefaultAsync();

            if (aggregateResult != null && aggregateResult["avgDownloadTime"] != BsonNull.Value)
            {
                statistics.AverageDownloadTimeMs = aggregateResult["avgDownloadTime"].AsDouble;
            }

            return statistics;
        }

        /// <summary>
        /// 异步清除所有数据.
        /// </summary>
        /// <returns>已完成任务.</returns>
        public async Task ClearAllAsync()
        {
            try
            {
                // 删除所有集合数据
                var tasks = new List<Task<DeleteResult>>
                {
                    this.crawlResultsCollection.DeleteManyAsync(FilterDefinition<CrawlResult>.Empty),
                    this.crawlStatesCollection.DeleteManyAsync(FilterDefinition<CrawlState>.Empty),
                    this.urlStatesCollection.DeleteManyAsync(FilterDefinition<UrlState>.Empty),
                    this.extractedDataCollection.DeleteManyAsync(FilterDefinition<ExtractedData>.Empty),
                    this.linksCollection.DeleteManyAsync(FilterDefinition<Link>.Empty),
                    this.imagesCollection.DeleteManyAsync(FilterDefinition<Image>.Empty),
                };

                await Task.WhenAll(tasks);
                this.logger.LogInformation("Cleared all data from MongoDB storage");
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to clear all data");
                throw;
            }
        }

        /// <summary>
        /// 异步列出所有被记录引用过的内容块路径（供 blob 垃圾回收比对）.
        /// </summary>
        /// <returns>去重后的相对路径集合.</returns>
        public async Task<IReadOnlyCollection<string>> GetReferencedContentFilesAsync()
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 只取 downloadResult.contentFile 一个字段，别把整条（可能带正文的）文档拉回来
            var projection = new BsonDocumentProjectionDefinition<CrawlResult>(
                new BsonDocument { { "_id", 0 }, { "v", "$downloadResult.contentFile" } });

            using var cursor = await this.crawlResultsCollection
                .Find(FilterDefinition<CrawlResult>.Empty)
                .Project(projection)
                .ToCursorAsync();

            while (await cursor.MoveNextAsync())
            {
                foreach (var document in cursor.Current)
                {
                    if (document.TryGetValue("v", out var value) && value.IsString && value.AsString.Length > 0)
                    {
                        referenced.Add(value.AsString);
                    }
                }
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
            var filter = onlyFailures
                ? Builders<CrawlResult>.Filter.Eq(cr => cr.DownloadResult.IsSuccess, false)
                : Builders<CrawlResult>.Filter.Empty;

            return await this.crawlResultsCollection
                .Find(filter)
                .Sort(Builders<CrawlResult>.Sort.Descending(cr => cr.ProcessedAt))
                .Skip(Math.Max(0, offset))
                .Limit(Math.Max(0, limit))
                .ToListAsync();
        }

        /// <summary>
        /// 汇总错误情况：总数、失败数、按状态码聚合后再映射成错误类型.
        /// </summary>
        /// <returns>错误汇总.</returns>
        public async Task<CrawlErrorSummary> GetErrorSummaryAsync()
        {
            var total = await this.crawlResultsCollection
                .CountDocumentsAsync(FilterDefinition<CrawlResult>.Empty);

            var failureFilter = Builders<CrawlResult>.Filter.Eq(cr => cr.DownloadResult.IsSuccess, false);
            var grouped = await this.crawlResultsCollection
                .Aggregate()
                .Match(failureFilter)
                .Group(
                    cr => cr.DownloadResult.StatusCode,
                    g => new { StatusCode = g.Key, Count = g.Count() })
                .ToListAsync();

            var buckets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in grouped)
            {
                var type = ErrorClassifier.Classify(item.StatusCode, null);
                buckets[type] = buckets.TryGetValue(type, out var existing) ? existing + item.Count : item.Count;
            }

            return CrawlErrorSummary.FromBuckets(total, buckets);
        }

        /// <summary>
        /// 异步备份数据：把每个集合导出为 JSONL（一行一个 Extended JSON 文档）并写 manifest.
        /// </summary>
        /// <param name="backupPath">备份目录（不存在会自动创建）.</param>
        /// <returns>已完成任务.</returns>
        /// <remarks>
        /// 不依赖 mongodump 之类的外部工具：纯驱动导出，进程内可完成，CI 里也能直接断言结果。
        /// 每个集合导出后会核对"已写行数 == 库里文档数"，对不上直接抛异常，避免产出半个备份还报成功。
        /// </remarks>
        public async Task BackupAsync(string backupPath)
        {
            if (string.IsNullOrWhiteSpace(backupPath))
            {
                throw new ArgumentException("备份路径不能为空", nameof(backupPath));
            }

            Directory.CreateDirectory(backupPath);

            var collections = new[] { "crawlResults", "crawlStates", "urlStates", "extractedData", "links", "images" };
            var entries = new List<object>();
            var jsonSettings = new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson };

            foreach (var name in collections)
            {
                var collection = this.database.GetCollection<BsonDocument>(name);
                var expected = await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty);
                var filePath = Path.Combine(backupPath, name + ".jsonl");

                long written = 0;
                await using (var writer = new StreamWriter(filePath, append: false, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    using var cursor = await collection.FindAsync(FilterDefinition<BsonDocument>.Empty);
                    while (await cursor.MoveNextAsync())
                    {
                        foreach (var document in cursor.Current)
                        {
                            await writer.WriteLineAsync(document.ToJson(jsonSettings));
                            written++;
                        }
                    }
                }

                if (written != expected)
                {
                    throw new InvalidOperationException(
                        $"MongoDB 备份不完整：集合 {name} 应有 {expected} 条，实际导出 {written} 条（{filePath}）");
                }

                entries.Add(new { collection = name, documents = written, file = Path.GetFileName(filePath) });
                this.logger.LogInformation("MongoDB 备份集合 {Collection}：{Count} 条", name, written);
            }

            var manifest = new
            {
                database = this.databaseName,
                createdAtUtc = DateTime.UtcNow,
                collections = entries,
            };

            await File.WriteAllTextAsync(
                Path.Combine(backupPath, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(manifest, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        /// <summary>
        /// 异步保存爬取状态.
        /// </summary>
        /// <param name="state">爬取状态.</param>
        /// <returns>已完成任务.</returns>
        public async Task SaveCrawlStateAsync(CrawlState state)
        {
            await this.crawlStatesCollection.ReplaceOneAsync(
                Builders<CrawlState>.Filter.Eq(cs => cs.JobId, state.JobId),
                state,
                new ReplaceOptions { IsUpsert = true });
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

            var filter = Builders<CrawlState>.Filter.Eq(cs => cs.JobId, jobId);
            return await this.crawlStatesCollection.Find(filter).FirstOrDefaultAsync();
        }

        /// <summary>
        /// 异步保存URL状态.
        /// </summary>
        /// <param name="state">URL状态.</param>
        /// <returns>已完成任务.</returns>
        public async Task SaveUrlStateAsync(UrlState state)
        {
            await this.urlStatesCollection.ReplaceOneAsync(
                Builders<UrlState>.Filter.Eq(us => us.Url, state.Url),
                state,
                new ReplaceOptions { IsUpsert = true });
        }

        /// <summary>
        /// 异步获取指定URL的URL状态.
        /// </summary>
        /// <param name="url">URL.</param>
        /// <returns>URL状态.</returns>
        public async Task<UrlState?> GetUrlStateAsync(string url)
        {
            var filter = Builders<UrlState>.Filter.Eq(us => us.Url, url);
            return await this.urlStatesCollection.Find(filter).FirstOrDefaultAsync();
        }

        /// <summary>
        /// 关闭数据库连接.
        /// </summary>
        /// <returns>已完成任务.</returns>
        public async Task ShutdownAsync()
        {
            try
            {
                // MongoDB客户端不需要显式关闭
                this.logger.LogInformation("MongoDB storage shutdown");
                await Task.CompletedTask;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to shutdown MongoDB storage");
            }
        }

        /// <summary>
        /// 异步保存爬取统计信息.
        /// </summary>
        /// <param name="statistics">爬取统计信息.</param>
        /// <returns>已完成任务.</returns>
        public async Task SaveStatisticsAsync(CrawlStatistics statistics)
        {
            try
            {
                var statisticsCollection = this.database.GetCollection<CrawlStatistics>("statistics");
                
                // 使用替换或插入操作
                var filter = Builders<CrawlStatistics>.Filter.Eq(s => s.JobId, statistics.JobId);
                var options = new ReplaceOptions { IsUpsert = true };
                
                await statisticsCollection.ReplaceOneAsync(filter, statistics, options);
                this.logger.LogDebug("Statistics saved to MongoDB for job: {JobId}", statistics.JobId);
            }
            catch (Exception ex)
            {
                // 不吞：统计写失败要让上层看到（CrawlerEngine 的两个调用点都已 catch 并记录），
                // 否则运行一段时间后统计全丢，日志里却什么都看不出来
                this.logger.LogError(ex, "Failed to save statistics to MongoDB");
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
        /// 释放资源.
        /// </summary>
        /// <param name="disposing">是否正在释放.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!this.disposed)
            {
                if (disposing)
                {
                    // MongoDB客户端不需要显式释放
                }

                this.disposed = true;
            }
        }

        /// <summary>
        /// 解析数据库名称：连接串里显式带了库名（mongodb://host:port/mydb）就用它，
        /// 这样集成测试、多环境下可以各自隔离；没带时退回默认的 crawler。
        /// </summary>
        /// <param name="connectionString">数据库连接字符串.</param>
        /// <returns>数据库名称.</returns>
        private static string ResolveDatabaseName(string connectionString)
        {
            try
            {
                var databaseName = MongoUrl.Create(connectionString).DatabaseName;
                return string.IsNullOrWhiteSpace(databaseName) ? "crawler" : databaseName;
            }
            catch (Exception)
            {
                // 连接串格式异常时不要因为解析库名把构造搞崩，交给 MongoClient 去报真正的连接错误
                return "crawler";
            }
        }

        /// <summary>
        /// 配置MongoDB序列化约定.
        /// </summary>
        private static void ConfigureSerialization()
        {
            // 使用camelCase命名约定
            var pack = new ConventionPack { new CamelCaseElementNameConvention() };
            ConventionRegistry.Register("CamelCase", pack, t => true);

            // 注册自定义类型映射
            // 注意：CrawlResult 没有 URL 字段，_id 没法映射成 request.url（BsonClassMap 只接受本类型的成员，
            // 映射嵌套成员会在构造时抛 ArgumentOutOfRangeException），所以 _id 交给服务端生成 ObjectId，
            // 由 CreateIndexesAsync 里 request.url 的唯一索引保证"一个 URL 一条文档"；
            // 同时允许 _id 这类文档里存在、实体里没有的字段，否则读回来会报
            // "Element '_id' does not match any field or property of class CrawlResult"。
            if (!BsonClassMap.IsClassMapRegistered(typeof(CrawlResult)))
            {
                BsonClassMap.RegisterClassMap<CrawlResult>(cm =>
                {
                    cm.AutoMap();
                    cm.SetIgnoreExtraElements(true);
                });
            }

            // EffectiveUrl 是由 FinalUrl/Url 算出来的只读属性。AutoMap 会把可读属性一并映射，
            // 于是每条文档里都会多一个 effectiveUrl 字段（纯冗余），读回时又没有 setter。
            // 在它自己的类映射里排除掉，比让实体项目去依赖 MongoDB.Bson 干净。
            if (!BsonClassMap.IsClassMapRegistered(typeof(DownloadResult)))
            {
                BsonClassMap.RegisterClassMap<DownloadResult>(cm =>
                {
                    cm.AutoMap();
                    cm.UnmapMember(d => d.EffectiveUrl);
                });
            }

            if (!BsonClassMap.IsClassMapRegistered(typeof(CrawlState)))
            {                BsonClassMap.RegisterClassMap<CrawlState>(cm =>
                {
                    cm.AutoMap();
                    cm.MapIdMember(cs => cs.JobId);
                });
            }

            if (!BsonClassMap.IsClassMapRegistered(typeof(UrlState)))
            {
                BsonClassMap.RegisterClassMap<UrlState>(cm =>
                {
                    cm.AutoMap();
                    cm.MapIdMember(us => us.Url);
                });
            }
        }

        /// <summary>
        /// 创建数据库索引.
        /// </summary>
        /// <returns>任务.</returns>
        private async Task CreateIndexesAsync()
        {
            // CrawlResults 索引
            // request.url 唯一：SaveResultAsync 用 ReplaceOne(url, IsUpsert) 做幂等写入，
            // 没有唯一约束时并发写入同一 URL 会产生重复文档。
            await this.crawlResultsCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<CrawlResult>(
                    Builders<CrawlResult>.IndexKeys.Ascending(cr => cr.Request.Url),
                    new CreateIndexOptions { Unique = true }));

            await this.crawlResultsCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<CrawlResult>(
                    Builders<CrawlResult>.IndexKeys.Ascending(cr => cr.Request.Depth),
                    new CreateIndexOptions { Background = true }));

            await this.crawlResultsCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<CrawlResult>(
                    Builders<CrawlResult>.IndexKeys.Ascending(cr => cr.ProcessedAt),
                    new CreateIndexOptions { Background = true }));

            await this.crawlResultsCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<CrawlResult>(
                    Builders<CrawlResult>.IndexKeys.Ascending(cr => cr.DownloadResult.StatusCode),
                    new CreateIndexOptions { Background = true }));

            // UrlStates 索引
            await this.urlStatesCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<UrlState>(
                    Builders<UrlState>.IndexKeys.Ascending(us => us.ProcessedAt),
                    new CreateIndexOptions { Background = true }));

            // Links 索引
            await this.linksCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<Link>(
                    Builders<Link>.IndexKeys.Ascending(l => l.SourceUrl),
                    new CreateIndexOptions { Background = true }));

            await this.linksCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<Link>(
                    Builders<Link>.IndexKeys.Ascending(l => l.TargetUrl),
                    new CreateIndexOptions { Background = true }));

            // ExtractedData 索引
            await this.extractedDataCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<ExtractedData>(
                    Builders<ExtractedData>.IndexKeys.Ascending(ed => ed.Url),
                    new CreateIndexOptions { Background = true }));

            await this.extractedDataCollection.Indexes.CreateOneAsync(
                new CreateIndexModel<ExtractedData>(
                    Builders<ExtractedData>.IndexKeys.Ascending(ed => ed.DataKey),
                    new CreateIndexOptions { Background = true }));
        }
    }
}