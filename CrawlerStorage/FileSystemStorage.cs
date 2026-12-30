// <copyright file="FileSystemStorage.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerStorage;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenTelemetry.Trace;

/// <summary>
/// 文件系统存储提供程序.
/// </summary>
public class FileSystemStorage : IStorageProvider, IMetadataStore, IApiResponseIndex, IRawDataMaintenance, IReferenceSetDiagnostics
{
    /// <summary>
    /// 空壳页在错误分布里的桶名（HTTP 成功但没拿到有效内容）.
    /// </summary>
    private const string ShellOnlyBucket = "ContentInsufficient";

    /// <summary>
    /// 历史 RawData 清理时"扫描候选"的并发度。这一步只读文件、不改任何东西，
    /// 并发只影响这一段的墙钟时间；重写段仍然串行（原子替换的开销与并发无关）.
    /// </summary>
    private const int CleanupScanConcurrency = 4;

    /// <summary>
    /// 基础目录.
    /// </summary>
    private readonly string baseDirectory;

    /// <summary>
    /// 内容目录.
    /// </summary>
    private readonly string contentDirectory;

    /// <summary>
    /// 元数据目录.
    /// </summary>
    private readonly string metadataDirectory;

    /// <summary>
    /// 日志记录器.
    /// </summary>
    private readonly ILogger<FileSystemStorage> logger;

    /// <summary>
    /// JSON序列化设置.
    /// </summary>
    private readonly JsonSerializerSettings jsonSettings;

    /// <summary>
    /// URL 状态的内存索引：查询走索引，不再每次把 content 目录里所有结果文件读一遍再反序列化.
    /// </summary>
    private readonly ConcurrentDictionary<string, UrlState> urlIndex = new(StringComparer.Ordinal);

    /// <summary>
    /// 索引一次性构建的互斥量.
    /// </summary>
    private readonly SemaphoreSlim indexGate = new(1, 1);

    /// <summary>
    /// 索引是否已构建完成（1 表示完成）.
    /// </summary>
    private int indexReady;

    /// <summary>
    /// 后台 API 捕获索引文件（每行一个 JSON 条目，追加写）.
    /// </summary>
    private readonly string apiIndexPath;

    /// <summary>
    /// 接口索引的内存副本，key 为「页面地址 + 接口地址」，同键后写覆盖先写.
    /// </summary>
    private readonly ConcurrentDictionary<string, ApiResponseIndexEntry> apiIndex = new(StringComparer.Ordinal);

    /// <summary>
    /// 接口索引一次性加载的互斥量.
    /// </summary>
    private readonly SemaphoreSlim apiIndexGate = new(1, 1);

    /// <summary>
    /// 接口索引是否已加载（1 表示完成）.
    /// </summary>
    private int apiIndexReady;

    /// <summary>
    /// 接口索引文件写锁：追加写要保证整行不被打断.
    /// </summary>
    private readonly object apiIndexFileLock = new();

    /// <summary>
    /// 自上次压缩以来追加的行数，超过阈值后重写文件去掉重复行.
    /// </summary>
    private int apiIndexAppendedLines;

    /// <summary>
    /// 触发压缩的追加行数阈值.
    /// </summary>
    private const int ApiIndexCompactThreshold = 20000;

    /// <summary>
    /// 原子写的临时文件后缀：正式文件永远只被「改名覆盖」，不会边写边可见.
    /// </summary>
    private const string TempSuffix = ".tmp";

    /// <summary>
    /// 落盘编码：不写 BOM，与改造前的字节保持一致.
    /// </summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 构造期建目录失败时留下的异常；非 null 表示目录还没建好，等 <see cref="InitializeAsync"/> 再报.
    /// </summary>
    private Exception? directoryError;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemStorage"/> class.
    /// 初始化文件系统存储提供程序.
    /// </summary>
    /// <param name="baseDirectory">基础目录.</param>
    /// <param name="logger">日志记录器.</param>
    public FileSystemStorage(string? baseDirectory, ILogger<FileSystemStorage>? logger)
    {
        this.baseDirectory = baseDirectory ?? CrawlerDefaults.FileSystemDirectory;
        this.contentDirectory = Path.Combine(this.baseDirectory, "content");
        this.metadataDirectory = Path.Combine(this.baseDirectory, "metadata");
        this.apiIndexPath = Path.Combine(this.metadataDirectory, "api_index.jsonl");
        this.logger = logger ?? NullLogger<FileSystemStorage>.Instance;

        this.jsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore,
        };

        // 建目录失败不能在这里抛：「这个组件解析不出来」会被 DI 直接抛到宿主，
        // 进程当场退出，面板连 503 都拿不到 —— 而"存储不可用但服务还能答 503 + Retry-After"
        // 正是 <c>StorageReadinessGate</c> 的 Failed 档存在的意义。改到 InitializeAsync 里抛，
        // 由 StorageStartupState 接住并标成 Failed。
        try
        {
            this.EnsureDirectories();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            this.directoryError = ex;
            this.logger.LogError(
                ex,
                "文件存储目录当前不可用（{BaseDirectory}），延迟到 InitializeAsync 再报错：构造期抛异常会让宿主直接退出，面板拿不到 503",
                this.baseDirectory);
        }
    }

    /// <summary>
    /// 保存爬取结果.
    /// </summary>
    /// <param name="result">爬取结果.</param>
    /// <returns>任务.</returns>
    public async Task SaveAsync(CrawlResult result)
    {
        var stopwatch = Stopwatch.StartNew();

        // 创建OpenTelemetry追踪
        var tracer = TracerProvider.Default.GetTracer("CrawlerStorage");
        using var span = tracer.StartActiveSpan("SaveAsync", SpanKind.Internal);
        span.SetAttribute("url", result.Request.Url);
        span.SetAttribute("request_id", result.Request.RequestId ?? "unknown");
        span.SetAttribute("storage.type", "file_system");

        try
        {
            // 保存内容
            var contentPath = this.GetContentFilePath(result.Request.Url);
            await this.SaveContentAsync(contentPath, result);

            // 保存元数据
            var urlState = this.CreateUrlState(result);

            await this.SaveUrlStateAsync(urlState);
            this.IndexState(urlState);

            // 接口索引是辅助能力：写失败只影响检索，不能让整页存储失败
            try
            {
                await this.AppendApiIndexAsync(result).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to append API response index for {Url}", result.Request.Url);
            }

            this.logger.LogDebug("Saved content for {Url}", result.Request.Url);
            span.SetAttribute("success", true);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to save content for {Url}", result.Request.Url);
            span.SetAttribute("error", true);
            span.SetAttribute("error.message", ex.Message);
            span.SetAttribute("error.type", ex.GetType().Name);
            span.RecordException(ex);
            throw;
        }
        finally
        {
            stopwatch.Stop();
            span.SetAttribute("duration_ms", stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>
    /// 获取指定域名的爬取结果.
    /// </summary>
    /// <param name="domain">域名.</param>
    /// <param name="limit">最大返回数量.</param>
    /// <returns>爬取结果列表.</returns>
    public async Task<IEnumerable<CrawlResult>> GetByDomainAsync(string domain, int limit = 100)
    {
        await this.EnsureIndexAsync().ConfigureAwait(false);

        // 文件名的 host 段是 example_com 形式；索引里存的是原始 URL，这里按同样规则匹配
        var needle = domain.Replace('*', ' ').Replace('?', ' ').Trim();
        var results = new List<CrawlResult>();
        var failures = new List<Exception>();
        var slice = this.urlIndex.Values
            .Where(s => !string.IsNullOrEmpty(s.Url) && s.Url.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.ProcessedAt ?? s.DiscoveredAt)
            .Take(Math.Max(0, limit))
            .ToList();

        foreach (var state in slice)
        {
            var (result, error) = await this.TryReadResultByUrlAsync(state.Url).ConfigureAwait(false);
            if (result != null)
            {
                results.Add(result);
            }
            else if (error != null)
            {
                failures.Add(error);
            }
        }

        // 与最近列表同一口径：一条都读不到是故障（抛给上层），部分读不到返回部分并留痕
        if (failures.Count > 0 && results.Count == 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 0)
        {
            this.logger.LogWarning(
                "Domain query {Domain}: 索引命中 {Hit} 条，实得 {Returned} 条 —— {Missing} 条内容文件读不动",
                needle,
                slice.Count,
                results.Count,
                failures.Count);
        }

        return results;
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
        await this.EnsureIndexAsync().ConfigureAwait(false);

        var query = this.urlIndex.Values.AsEnumerable();
        if (onlyFailures)
        {
            // 老数据没有 IsSuccess 字段时按状态码判断，和 DownloadResult 的成功语义一致
            query = query.Where(s => s.IsSuccess.HasValue
                ? !s.IsSuccess.Value
                : s.StatusCode < 200 || s.StatusCode >= 300);
        }

        var slice = query
            .OrderByDescending(s => s.ProcessedAt ?? s.DiscoveredAt)
            .Skip(Math.Max(0, offset))
            .Take(Math.Max(0, limit))
            .ToList();

        var results = new List<CrawlResult>(slice.Count);
        var failures = new List<Exception>();
        foreach (var state in slice)
        {
            var (result, error) = await this.TryReadResultByUrlAsync(state.Url).ConfigureAwait(false);
            if (result != null)
            {
                results.Add(result);
            }
            else if (error != null)
            {
                failures.Add(error);
            }
        }

        // 一条都读不到 ≠ 没有数据：这是存储故障，抛给上层答 503。
        // 否则 /urls 会给出"total:1、urls:[]"这种自相矛盾的响应 —— 索引说有，列表说没有。
        if (failures.Count > 0 && results.Count == 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 0)
        {
            // 部分读不到：不整页失败（否则少数坏文件会让整页不可用），但必须留下痕迹
            this.logger.LogWarning(
                "Recent query: 取到 {Returned} 条，另有 {Failed} 条内容读不动（索引在、内容缺）",
                results.Count,
                failures.Count);
        }

        return results;
    }

    /// <summary>
    /// 汇总错误情况：优先用内存索引聚合，索引不完整时退回全量读取.
    /// </summary>
    /// <returns>错误汇总.</returns>
    public async Task<CrawlErrorSummary> GetErrorSummaryAsync()
    {
        await this.EnsureIndexAsync().ConfigureAwait(false);

        var states = this.urlIndex.Values.ToList();
        var indexComplete = states.Count > 0 && states.All(s => s.IsSuccess.HasValue);

        if (!indexComplete)
        {
            var all = await this.ReadAllResultsAsync().ConfigureAwait(false);
            var allBuckets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var shellOnly = 0;

            foreach (var result in all.Where(r => r.DownloadResult != null))
            {
                if (result.DownloadResult!.ContentQuality == ContentQuality.ShellOnly)
                {
                    // 空壳页：HTTP 成功但没内容，单独一类，别让它算进“成功”
                    shellOnly++;
                    allBuckets[ShellOnlyBucket] = allBuckets.TryGetValue(ShellOnlyBucket, out var shellExisting) ? shellExisting + 1 : 1;
                    continue;
                }

                if (result.DownloadResult.IsSuccess)
                {
                    continue;
                }

                var type = ErrorClassifier.Classify(
                    result.DownloadResult.StatusCode,
                    result.DownloadResult.ErrorMessage,
                    result.DownloadResult.ErrorType);
                allBuckets[type] = allBuckets.TryGetValue(type, out var existing) ? existing + 1 : 1;
            }

            return CrawlErrorSummary.FromBuckets(all.Count, allBuckets);
        }

        var buckets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var state in states)
        {
            if (state.IsContentInsufficient)
            {
                buckets[ShellOnlyBucket] = buckets.TryGetValue(ShellOnlyBucket, out var shellExisting) ? shellExisting + 1 : 1;
                continue;
            }

            if (state.IsSuccess != false)
            {
                continue;
            }

            var type = ErrorClassifier.Classify(
                state.StatusCode,
                string.IsNullOrEmpty(state.ErrorMessage) ? null : state.ErrorMessage,
                state.ErrorType);
            buckets[type] = buckets.TryGetValue(type, out var existing) ? existing + 1 : 1;
        }

        return CrawlErrorSummary.FromBuckets(states.Count, buckets);
    }

    /// <summary>
    /// 异步列出所有被记录引用过的内容块路径（供 blob 垃圾回收比对）.
    /// </summary>
    /// <returns>去重后的相对路径集合.</returns>
    public async Task<IReadOnlyCollection<string>> GetReferencedContentFilesAsync()
    {
        return (await this.CollectReferenceSetAsync()).Paths;
    }

    /// <summary>
    /// 枚举引用集并报告“扫了几条、几条读不出来”.
    /// </summary>
    /// <remarks>
    /// 文件后端一条结果一个 JSON，单条读失败（权限、半写、编码坏了）只会被记一条日志跳过。
    /// 如果把这个残缺集合直接交给 GC 做差集，失败那几条记录引用着的 blob 会被当成孤儿删掉，
    /// 所以必须把失败条数一起报上去，让 GC 自己决定要不要中止。
    /// </remarks>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>引用集快照.</returns>
    public async Task<ReferenceSetSnapshot> CollectReferenceSetAsync(CancellationToken cancellationToken = default)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        var scanned = 0;
        var unreadable = 0;

        // 最多留 5 条明细：够定位是哪几个文件，又不会把日志刷成一片
        const int MaxErrors = 5;

        var files = Directory.GetFiles(this.contentDirectory, "*.json", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scanned++;

            try
            {
                var json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                var result = this.DeserializeCrawlResult(json);
                if (result == null)
                {
                    // 解析成 null 也算“没读出来”：这条记录可能带着 ContentFile，不能假设它没有
                    unreadable++;
                    if (errors.Count < MaxErrors)
                    {
                        errors.Add($"{file}: 反序列化结果为空");
                    }

                    continue;
                }

                var contentFile = result.DownloadResult?.ContentFile;
                if (!string.IsNullOrEmpty(contentFile))
                {
                    referenced.Add(contentFile);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                unreadable++;
                if (errors.Count < MaxErrors)
                {
                    errors.Add($"{file}: {ex.Message}");
                }

                this.logger.LogWarning(ex, "Failed to read content file {File} while collecting blob references", file);
            }
        }

        return new ReferenceSetSnapshot
        {
            Paths = referenced,
            RecordsScanned = scanned,
            RecordsUnreadable = unreadable,
            Errors = errors,
        };
    }

    /// <summary>
    /// 清理历史原始字节：把内容文件里的 <c>Content.RawData</c> 置空，其它字段原样保留.
    /// </summary>
    /// <remarks>
    /// <para>文件后端一条结果就是一个 JSON，所以"清理"等于重写整份文件；为了不把几百兆一次性读进内存，
    /// 先扫一遍只记下候选（路径、处理时间、base64 长度），再按从旧到新取前 N 条重写。</para>
    /// <para>写入走 <c>.tmp</c> + <c>File.Move(覆盖)</c>，中途挂掉不会留下半份 JSON。
    /// blobs 目录一概不动：<c>ContentFile</c> 可能是二进制页面的唯一副本。</para>
    /// </remarks>
    /// <param name="options">清理参数.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>清理统计.</returns>
    public async Task<RawDataCleanupResult> ClearRawDataAsync(RawDataCleanupOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var stopwatch = Stopwatch.StartNew();
        var result = new RawDataCleanupResult { DryRun = options.DryRun };
        var cutoffUtc = options.CutoffUtc?.ToUniversalTime();
        var files = Directory.GetFiles(this.contentDirectory, "*.json", SearchOption.AllDirectories);
        // Scanned 与时间/条数无关，就是"扫过多少条记录"：与 Eligible 的差值表示本来就没有 RawData
        result.Scanned = files.LongLength;

        var candidates = new List<(string File, string Url, DateTime DownloadedAt, long Bytes)>();

        // 扫描阶段是纯读，可以并发：2 万条串行要 10 秒，4 路并发降到 3 秒左右（实测见 15.25）。
        // 重写阶段则不能靠并发救——瓶颈是"覆盖已存在的文件"那一步的元数据开销，4 路实测没有收益.
        var candidateLock = new object();
        var scanFailures = 0;
        using (var scanGate = new SemaphoreSlim(CleanupScanConcurrency, CleanupScanConcurrency))
        {
            var scans = files.Select(async file =>
            {
                await scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                    var content = JsonConvert.DeserializeObject<ContentFile>(json);
                    var rawData = content?.Content?.RawData;
                    if (content == null || string.IsNullOrEmpty(rawData))
                    {
                        return;
                    }

                    if (cutoffUtc.HasValue && ToUtc(content.DownloadedAt) >= cutoffUtc.Value)
                    {
                        return;
                    }

                    var entry = (file, content.Url, content.DownloadedAt, Base64ByteLength(rawData));
                    lock (candidateLock)
                    {
                        candidates.Add(entry);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 单个坏文件不影响整批：记一笔，跳过
                    Interlocked.Increment(ref scanFailures);
                    this.logger.LogWarning(ex, "Failed to inspect content file {File} for raw data cleanup", file);
                }
                finally
                {
                    scanGate.Release();
                }
            });

            await Task.WhenAll(scans).ConfigureAwait(false);
        }

        result.Failures += scanFailures;

        result.Eligible = candidates.Count;

        var selected = options.MaxRecords > 0
            ? candidates.OrderBy(c => c.DownloadedAt).Take(options.MaxRecords).ToList()
            : candidates.OrderBy(c => c.DownloadedAt).ToList();
        result.Selected = selected.Count;

        // 明细只留前 N 条（按处理时间从旧到新，和选中的顺序一致）：总条数看 Cleared / Selected
        var affected = new List<string>(Math.Min(selected.Count, RawDataCleanupResult.MaxAffectedUrls));

        if (options.DryRun)
        {
            foreach (var candidate in selected)
            {
                result.EstimatedBytesFreed += candidate.Bytes;
                if (affected.Count < RawDataCleanupResult.MaxAffectedUrls)
                {
                    affected.Add(candidate.Url);
                }
            }
        }
        else
        {
            // 串行重写，不并行：瓶颈不是 CPU 也不是并发度，而是"写 tmp + 覆盖已存在的文件"这一步。
            // 本机实测（300 文件、约 6KB/份）：直接覆盖写 0.7ms/文件，但那样崩溃会留半份 JSON；
            // 走 tmp+Move(overwrite) 是 9.7~13.4ms/文件，File.Replace 更差（20.5ms），
            // 先删再改名 10.9ms——换哪种原子替换都一样，且 4 路并发实测没有收益（97s vs 106s）。
            // 结论：保住原子性，接受约 50 文件/秒的吞吐，按 MaxRecords 分批在空闲时段跑.
            foreach (var candidate in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var json = await File.ReadAllTextAsync(candidate.File, cancellationToken).ConfigureAwait(false);
                    var content = JsonConvert.DeserializeObject<ContentFile>(json);
                    if (content?.Content?.RawData == null)
                    {
                        // 上一轮或别的进程已经清过了
                        continue;
                    }

                    content.Content.RawData = null;
                    var rewritten = JsonConvert.SerializeObject(content, this.jsonSettings);
                    // 与记录写入同一套原子写：临时名带进程号与 GUID，不会和并发的保存踩同一个 .tmp
                    await WriteAtomicAsync(candidate.File, rewritten, cancellationToken).ConfigureAwait(false);

                    result.Cleared++;
                    result.EstimatedBytesFreed += candidate.Bytes;
                    if (affected.Count < RawDataCleanupResult.MaxAffectedUrls)
                    {
                        affected.Add(candidate.Url);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.Failures++;
                    this.logger.LogWarning(ex, "Failed to clear raw data in {File}", candidate.File);
                }
            }
        }

        stopwatch.Stop();
        result.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
        result.AffectedUrls = affected;

        // 失败的那几条仍然带 RawData、也仍然满足时间条件，所以不计入"已清"，自然留在 remaining 里
        result.Remaining = Math.Max(0, result.Eligible - result.Cleared);

        this.logger.LogInformation(
            "Raw data cleanup on file storage: scanned {Scanned}, eligible {Eligible}, selected {Selected}, cleared {Cleared}, remaining {Remaining}, ~{Bytes} bytes, dryRun={DryRun}, failures {Failures}",
            result.Scanned,
            result.Eligible,
            result.Selected,
            result.Cleared,
            result.Remaining,
            result.EstimatedBytesFreed,
            result.DryRun,
            result.Failures);

        return result;
    }

    /// <summary>
    /// 把落盘时间折算成 UTC.
    /// </summary>
    /// <remarks>
    /// JSON 里存的是 UTC，但 Newtonsoft 反序列化后 Kind 可能是 Local 或 Unspecified，
    /// 直接和 UTC 比较会差 8 小时，导致"30 天前"筛错一天.
    /// </remarks>
    /// <param name="value">落盘时间.</param>
    /// <returns>UTC 时间.</returns>
    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>
    /// 由 base64 长度推算原始字节数，不解码.
    /// </summary>
    /// <param name="base64">base64 字符串.</param>
    /// <returns>字节数.</returns>
    private static long Base64ByteLength(string base64)
    {
        if (base64.Length == 0)
        {
            return 0;
        }

        var padding = 0;
        if (base64[^1] == '=')
        {
            padding++;
        }

        if (base64.Length > 1 && base64[^2] == '=')
        {
            padding++;
        }

        return (base64.Length / 4L * 3) - padding;
    }

    /// <summary>
    /// 读取全部结果 JSON；单条坏文件只告警跳过，不阻断整批.
    /// </summary>
    /// <returns>结果列表.</returns>
    private async Task<List<CrawlResult>> ReadAllResultsAsync()
    {
        var results = new List<CrawlResult>();
        var files = Directory.GetFiles(this.contentDirectory, "*.json", SearchOption.AllDirectories);

        foreach (var file in files)
        {
            try
            {
                var content = await File.ReadAllTextAsync(file);
                var result = this.DeserializeCrawlResult(content);
                if (result != null)
                {
                    results.Add(result);
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to read content file {File}", file);
            }
        }

        return results;
    }

    /// <summary>
    /// 由爬取结果生成 URL 状态（索引与状态文件共用同一份字段）.
    /// </summary>
    /// <param name="result">爬取结果.</param>
    /// <returns>URL 状态.</returns>
    private UrlState CreateUrlState(CrawlResult result) => new()
    {
        Url = result.Request.Url,
        DiscoveredAt = result.Request.QueuedAt ?? result.ProcessedAt, // 记录真实入队时间，缺失时退化为处理时间
        ProcessedAt = result.ProcessedAt,
        StatusCode = result.DownloadResult.StatusCode,
        ContentLength = result.DownloadResult.ContentLength,
        ContentType = result.DownloadResult.ContentType,
        DownloadTime = TimeSpan.FromMilliseconds(result.DownloadResult.DownloadTimeMs),
        IsSuccess = result.DownloadResult.IsSuccess,
        IsContentInsufficient = result.DownloadResult.ContentQuality == ContentQuality.ShellOnly,
        ErrorMessage = result.DownloadResult.ErrorMessage,
        ErrorType = result.DownloadResult.ErrorType,
        IsTruncated = result.DownloadResult.IsTruncated,

        // 条件请求的两个校验器：原样存服务端给的值（ETag 可能带 W/ 前缀，不能改写）
        ETag = GetHeader(result.DownloadResult.Headers, "ETag"),
        LastModified = GetHeader(result.DownloadResult.Headers, "Last-Modified"),
    };

    /// <summary>
    /// 取一个响应头（大小写不敏感；缺失返回空串）.
    /// </summary>
    /// <param name="headers">响应头字典.</param>
    /// <param name="name">头名.</param>
    /// <returns>头值，缺失为空串.</returns>
    private static string GetHeader(IDictionary<string, string>? headers, string name)
    {
        if (headers == null || headers.Count == 0)
        {
            return string.Empty;
        }

        foreach (var pair in headers)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value ?? string.Empty;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// 把一条 URL 状态写入内存索引.
    /// </summary>
    /// <param name="state">URL 状态.</param>
    private void IndexState(UrlState state)
    {
        if (!string.IsNullOrEmpty(state.Url))
        {
            this.urlIndex[state.Url] = state;
        }
    }

    /// <summary>
    /// 首次查询时构建索引：优先读体积很小的 url 状态文件；老数据集没有状态文件时退回扫描内容文件.
    /// </summary>
    /// <returns>任务.</returns>
    private async Task EnsureIndexAsync()
    {
        if (Volatile.Read(ref this.indexReady) == 1)
        {
            return;
        }

        await this.indexGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref this.indexReady) == 1)
            {
                return;
            }

            var statesDirectory = Path.Combine(this.metadataDirectory, "url_states");

            // 不能用 Directory.Exists 当守卫：目录被拒读时它也返回 false，
            // 于是"读不到"被当成"真的没有数据"，索引停在空、随后又被标记成已构建 ——
            // 结果是面板显示 0 条，改好权限也不恢复（第 79 项）。
            // 这里直接列举，只把 DirectoryNotFoundException（真的还没建目录）当成空集合，
            // 其余的 UnauthorizedAccessException / IOException 一律抛给调用方去降级成 503。
            var stateFiles = GetFilesOrEmpty(statesDirectory, "*.json");
            if (stateFiles.Length > 0)
            {
                // 小文件逐个 await 会被 open/close 的延迟拖住：限并发后 2000 条从 ~1.5s 降到几百毫秒
                await Parallel.ForEachAsync(
                    stateFiles,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount),
                        CancellationToken = CancellationToken.None,
                    },
                    async (file, ct) =>
                    {
                        try
                        {
                            var state = JsonConvert.DeserializeObject<UrlState>(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
                            if (state != null)
                            {
                                this.IndexState(state);
                            }
                        }
                        catch (Exception ex)
                        {
                            this.logger.LogWarning(ex, "Failed to read URL state file {File}", file);
                        }
                    }).ConfigureAwait(false);
            }

            // 历史版本只写过内容文件：索引为空但目录里有数据时，做一次性重建
            // 与上面同理：目录不存在才是空，不可读必须抛出来（否则索引会停在空并被标记已构建）
            var contentFiles = this.urlIndex.IsEmpty
                ? GetFilesOrEmpty(this.contentDirectory, "*.json", SearchOption.AllDirectories)
                : Array.Empty<string>();

            if (contentFiles.Length > 0)
            {
                foreach (var file in contentFiles)
                {
                    try
                    {
                        var content = JsonConvert.DeserializeObject<ContentFile>(await File.ReadAllTextAsync(file).ConfigureAwait(false));
                        if (content == null || string.IsNullOrEmpty(content.Url))
                        {
                            continue;
                        }

                        this.urlIndex[content.Url] = new UrlState
                        {
                            Url = content.Url,
                            DiscoveredAt = content.DownloadedAt,
                            ProcessedAt = content.DownloadedAt,
                            StatusCode = content.Metadata.StatusCode,
                            ContentLength = content.Metadata.ContentLength,
                            ContentType = content.Metadata.ContentType,
                            DownloadTime = TimeSpan.FromMilliseconds(content.Metadata.DownloadTimeMs),
                            IsSuccess = content.Metadata.IsSuccess,
                            IsContentInsufficient = content.Metadata.IsContentInsufficient,
                            ErrorMessage = content.Metadata.ErrorMessage ?? string.Empty,
                            ErrorType = content.Metadata.ErrorType,
                        };
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogWarning(ex, "Failed to index content file {File}", file);
                    }
                }
            }

            Volatile.Write(ref this.indexReady, 1);
            this.logger.LogInformation("File storage index built with {Count} entries", this.urlIndex.Count);
        }
        finally
        {
            this.indexGate.Release();
        }
    }

    /// <summary>
    /// 列举目录下的文件；目录不存在按"空集合"处理，其余失败（权限、I/O）照实抛出.
    /// </summary>
    /// <param name="directory">目录路径.</param>
    /// <param name="pattern">文件名模式.</param>
    /// <param name="option">是否递归.</param>
    /// <returns>文件路径数组；目录不存在时为空数组.</returns>
    /// <remarks>
    /// 存在的意义：<see cref="Directory.Exists"/> 在"目录不存在"和"目录不可访问"两种情况下都返回 false，
    /// 用它做守卫会把"读不到"静默降级成"没有数据"、再把空索引标记成已构建，面板于是一直显示 0 条。
    /// 这里只把前者当空，后者抛给上层去答 503。
    /// </remarks>
    private static string[] GetFilesOrEmpty(string directory, string pattern, SearchOption option = SearchOption.TopDirectoryOnly)
    {
        try
        {
            return Directory.GetFiles(directory, pattern, option);
        }
        catch (DirectoryNotFoundException)
        {
            // 首次运行、或还没写过任何记录：目录确实不存在，这是正常的"没有"
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 按 URL 读取一条完整结果；文件缺失时返回 null（索引可能比磁盘新）.
    /// </summary>
    /// <param name="url">目标 URL.</param>
    /// <returns>爬取结果.</returns>
    private async Task<CrawlResult?> ReadResultByUrlAsync(string url)
    {
        var (result, error) = await this.TryReadResultByUrlAsync(url).ConfigureAwait(false);
        if (error != null)
        {
            this.logger.LogWarning(error, "Failed to read content for {Url}", url);
        }

        return result;
    }

    /// <summary>
    /// 按 URL 读取一条完整结果，把"真的没有"和"读不动"区分开.
    /// </summary>
    /// <param name="url">目标 URL.</param>
    /// <returns>结果与异常：<c>(null, null)</c> 表示文件确实不存在，<c>(null, ex)</c> 表示读取失败.</returns>
    /// <remarks>
    /// <para>
    /// 第 79 项：不能用 <see cref="File.Exists"/> 当守卫 —— 目录被拒读时它也返回 false，
    /// 于是"读不动"被当成"真的没有"，调用方跳过这一条，响应就变成"索引里有 N 条、列表里 0 条"。
    /// 这里直接读文件，只把 <see cref="FileNotFoundException"/> / <see cref="DirectoryNotFoundException"/>
    /// （索引比磁盘新、内容被清理）当成"没有"，其余失败交给调用方决定整体降级还是部分返回。
    /// </para>
    /// </remarks>
    private async Task<(CrawlResult? Result, Exception? Error)> TryReadResultByUrlAsync(string url)
    {
        try
        {
            var path = this.GetContentFilePath(url);
            var text = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            return (this.DeserializeCrawlResult(text), null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // 索引里有、磁盘上没有：不是故障，只是索引比磁盘新
            return (null, null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    /// <summary>
    /// 获取指定URL的爬取结果.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>爬取结果.</returns>
    public async Task<CrawlResult?> GetByUrlAsync(string url)
    {
        // 新命名规则下路径可直接算出：O(1) 读取，不再遍历全部分片
        var directPath = this.GetContentFilePath(url);
        if (File.Exists(directPath))
        {
            try
            {
                var direct = this.DeserializeCrawlResult(await File.ReadAllTextAsync(directPath));
                if (direct?.Request?.Url == url)
                {
                    return direct;
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to read content file {File}", directPath);
            }
        }

        // 兼容历史 GUID 命名的旧文件
        var files = Directory.GetFiles(this.contentDirectory, "*.json", SearchOption.AllDirectories);

        foreach (var file in files)
        {
            try
            {
                var content = await File.ReadAllTextAsync(file);
                var result = this.DeserializeCrawlResult(content);
                if (result?.Request?.Url == url)
                {
                    return result;
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to read content file {File}", file);
            }
        }

        return null;
    }

    /// <summary>
    /// 获取总记录数.
    /// </summary>
    /// <returns>记录数.</returns>
    public async Task<long> GetTotalCountAsync()
    {
        await this.EnsureIndexAsync().ConfigureAwait(false);
        return this.urlIndex.Count;
    }

    /// <summary>
    /// 删除指定URL的爬取结果.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>是否删除成功.</returns>
    public async Task<bool> DeleteAsync(string url)
    {
        var directPath = this.GetContentFilePath(url);
        var deleted = false;

        if (File.Exists(directPath))
        {
            File.Delete(directPath);
            deleted = true;
        }

        // 兼容历史 GUID 命名的旧文件
        var files = Directory.GetFiles(this.contentDirectory, "*.json", SearchOption.AllDirectories);

        foreach (var file in files)
        {
            if (string.Equals(file, directPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var content = await File.ReadAllTextAsync(file);
                var contentInfo = JsonConvert.DeserializeObject<ContentFile>(content);
                if (contentInfo?.Url == url)
                {
                    File.Delete(file);
                    deleted = true;
                    break;
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to delete content for {Url}", url);
            }
        }

        if (deleted)
        {
            var urlStateFile = this.GetUrlStateFilePath(url);
            if (File.Exists(urlStateFile))
            {
                File.Delete(urlStateFile);
            }

            this.urlIndex.TryRemove(url, out _);
        }

        return deleted;
    }

    /// <summary>
    /// 批量保存爬取结果.
    /// </summary>
    /// <param name="results">爬取结果列表.</param>
    /// <returns>任务.</returns>
    public async Task BatchSaveAsync(List<CrawlResult> results)
    {
        try
        {
            if (results == null || results.Count == 0)
            {
                return;
            }

            // 有界并发：4 个 IO 并行，全部异步完成，避免 Parallel.ForEach 里 .Wait() 阻塞线程并把异常包成 AggregateException
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = results.Select(async result =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var contentPath = this.GetContentFilePath(result.Request.Url);
                    await this.SaveContentAsync(contentPath, result).ConfigureAwait(false);

                    // 保存元数据
                    var urlState = this.CreateUrlState(result);

                    await this.SaveUrlStateAsync(urlState).ConfigureAwait(false);
                    this.IndexState(urlState);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);

            this.logger.LogDebug("Batch saved {Count} crawl results", results.Count);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to batch save crawl results");
            throw;
        }
    }

    /// <summary>
    /// 保存爬取状态.
    /// </summary>
    /// <param name="state">爬取状态.</param>
    /// <returns>任务.</returns>
    public async Task SaveCrawlStateAsync(CrawlState state)
    {
        var filePath = Path.Combine(this.metadataDirectory, "crawl_states", $"{state.JobId}.json");
        var json = JsonConvert.SerializeObject(state, this.jsonSettings);
        await WriteAtomicAsync(filePath, json).ConfigureAwait(false);
    }

    /// <summary>
    /// 获取指定JobID的爬取状态.
    /// </summary>
    /// <param name="jobId">JobID.</param>
    /// <returns>爬取状态.</returns>
    public async Task<CrawlState?> GetCrawlStateAsync(string? jobId)
    {
        var filePath = Path.Combine(this.metadataDirectory, "crawl_states", $"{jobId}.json");
        if (!File.Exists(filePath))
        {
            return null;
        }

        var json = await File.ReadAllTextAsync(filePath);
        return JsonConvert.DeserializeObject<CrawlState>(json);
    }

    /// <summary>
    /// 保存URL状态.
    /// </summary>
    /// <param name="state">URL状态.</param>
    /// <returns>任务.</returns>
    public async Task SaveUrlStateAsync(UrlState state)
    {
        var filePath = this.GetUrlStateFilePath(state.Url);
        var json = JsonConvert.SerializeObject(state, this.jsonSettings);
        await WriteAtomicAsync(filePath, json).ConfigureAwait(false);
    }

    /// <summary>
    /// 获取指定URL的URL状态.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>URL状态.</returns>
    public async Task<UrlState?> GetUrlStateAsync(string url)
    {
        var filePath = this.GetUrlStateFilePath(url);
        if (!File.Exists(filePath))
        {
            return null;
        }

        var json = await File.ReadAllTextAsync(filePath);
        return JsonConvert.DeserializeObject<UrlState>(json);
    }

    /// <summary>
    /// 初始化文件系统存储.
    /// </summary>
    /// <returns>任务.</returns>
    public Task InitializeAsync()
    {
        // 构造期没建成目录的话，这里再建一次；仍然失败就把异常抛出去，
        // 由 StorageStartupState 记成 Failed 态 —— 那之后所有读端点按「终态 + Retry-After 60」应答，
        // 而不是让面板连到一个已经退出的进程上。
        if (this.directoryError is not null)
        {
            this.EnsureDirectories();
            this.directoryError = null;
            this.logger.LogInformation("文件存储目录已恢复可用：{BaseDirectory}", this.baseDirectory);
        }

        // 上次进程被杀时可能留下写完但还没改名的临时文件：开机扫一次，正式文件不受影响
        var stale = this.CleanupStaleTempFiles();
        if (stale > 0)
        {
            this.logger.LogWarning("Removed {Count} stale temp file(s) left by a previous run under {BaseDirectory}", stale, this.baseDirectory);
        }

        this.logger.LogInformation("File system storage initialized at {BaseDirectory}", this.baseDirectory);

        // 索引在后台预热：重启后第一次查列表/统计不必等全量构建（构建期间查询会在 indexGate 上排队，结果仍正确）
        _ = Task.Run(async () =>
        {
            try
            {
                await this.EnsureIndexAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to warm the file storage index");
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// 关闭文件系统存储.
    /// </summary>
    /// <returns>任务.</returns>
    public Task ShutdownAsync()
    {
        this.logger.LogInformation("File system storage shutdown");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 获取统计信息.
    /// </summary>
    /// <returns>统计信息.</returns>
    public async Task<CrawlStatistics> GetStatisticsAsync()
    {
        // 不再优先返回 metadata/statistics.json：那是引擎在运行期写下的"本轮快照"
        // （TotalUrlsProcessed = 本轮 scheduler.ProcessedCount）。库里已有 10000 条、这一轮只抓了 1 条时，
        // 任何调 IStorageProvider.GetStatisticsAsync 的使用方（库消费者、诊断脚本）都会拿到 1。
        // 统计必须以磁盘上的记录为准，这里改为全部走内存索引重算。
        // 文件仍然写（SaveStatisticsAsync），作为运行期快照供人查看，但不再参与本方法的返回值。
        var stats = new CrawlStatistics();

        try
        {
            await this.EnsureIndexAsync().ConfigureAwait(false);

            // 统计全部走内存索引：不再逐个读内容文件，也不再有"最多分析 1000 个"的截断
            var states = this.urlIndex.Values.ToList();

            stats.TotalUrlsProcessed = states.Count;
            stats.TotalUrlsDiscovered = states.Count;

            long totalDownloadSize = 0;
            long totalDownloadTime = 0;
            int successCount = 0;
            int errorCount = 0;
            int analyzedCount = 0;
            var domainStats = new Dictionary<string, DomainStatistics>();

            foreach (var state in states)
            {
                analyzedCount++;

                // 与内容文件口径一致：2xx/3xx 记成功
                var isSuccess = state.StatusCode >= 200 && state.StatusCode < 400;
                if (isSuccess)
                {
                    successCount++;
                }
                else
                {
                    errorCount++;
                }

                var contentLength = state.ContentLength;
                var downloadTime = (long)state.DownloadTime.TotalMilliseconds;

                totalDownloadSize += contentLength;
                totalDownloadTime += downloadTime;

                var domain = GetDomainFromUrl(state.Url);
                if (string.IsNullOrEmpty(domain))
                {
                    continue;
                }

                if (!domainStats.TryGetValue(domain, out DomainStatistics? domainStat))
                {
                    domainStat = new DomainStatistics();
                    domainStats[domain] = domainStat;
                }

                domainStat.UrlsProcessed++;
                domainStat.TotalDownloadSize += contentLength;
                domainStat.AverageDownloadTimeMs = ((domainStat.AverageDownloadTimeMs * (domainStat.UrlsProcessed - 1)) + downloadTime) / domainStat.UrlsProcessed;

                if (isSuccess)
                {
                    domainStat.SuccessCount++;
                }
                else
                {
                    domainStat.ErrorCount++;
                }
            }

            // 更新统计信息
            stats.SuccessCount = successCount;
            stats.ErrorCount = errorCount;
            stats.TotalDownloadSize = totalDownloadSize;
            // 分母应是真正分析过的文件数：原来除以全部文件数，文件超过 1000 个时平均值被稀释
            stats.AverageDownloadTimeMs = analyzedCount > 0 ? (double)totalDownloadTime / analyzedCount : 0;
            stats.DomainStats = domainStats;
            stats.LastUpdateTime = DateTime.UtcNow;

            this.logger.LogInformation(
                "Generated statistics: {TotalUrls} URLs, {SuccessCount} successes, {ErrorCount} errors, " +
                "{TotalDownloadSize} bytes downloaded, {AverageDownloadTimeMs} ms average download time",
                stats.TotalUrlsProcessed,
                stats.SuccessCount,
                stats.ErrorCount,
                stats.TotalDownloadSize,
                stats.AverageDownloadTimeMs);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to generate statistics");
        }

        return stats;
    }

    /// <summary>
    /// 清空所有数据.
    /// </summary>
    /// <returns>任务.</returns>
    public async Task ClearAllAsync()
    {
        try
        {
            // 删除所有子目录和文件
            var directories = new[] { this.contentDirectory, this.metadataDirectory };

            foreach (var directory in directories)
            {
                if (Directory.Exists(directory))
                {
                    await this.DeleteDirectoryRecursiveAsync(directory);
                    this.logger.LogInformation("Cleared directory: {Directory}", directory);
                }
            }

            // 重新创建目录结构
            this.EnsureDirectories();
            this.urlIndex.Clear();
            Volatile.Write(ref this.indexReady, 1);

            this.logger.LogInformation("All data cleared successfully");
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to clear all data");
            throw;
        }
    }

    /// <summary>
    /// 备份数据.
    /// </summary>
    /// <param name="backupPath">备份路径.</param>
    /// <returns>任务.</returns>
    public async Task BackupAsync(string backupPath)
    {
        try
        {
            if (string.IsNullOrEmpty(backupPath))
            {
                throw new ArgumentException("Backup path cannot be null or empty", nameof(backupPath));
            }

            // 确保备份目录存在
            var backupDir = Path.GetDirectoryName(backupPath);
            if (!string.IsNullOrEmpty(backupDir) && !Directory.Exists(backupDir))
            {
                Directory.CreateDirectory(backupDir);
            }

            // 如果备份路径是文件，则创建zip备份
            if (Path.HasExtension(backupPath))
            {
                await this.CreateZipBackupAsync(backupPath);
            }
            else
            {
                // 如果是目录，则复制整个目录结构
                await this.CopyDirectoryAsync(this.baseDirectory, backupPath);
            }

            this.logger.LogInformation("Backup created successfully: {BackupPath}", backupPath);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to create backup: {BackupPath}", backupPath);
            throw;
        }
    }

    /// <summary>
    /// 从URL中提取域名.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>域名.</returns>
    private static string? GetDomainFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            return uri.Host;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从URL中提取路径.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>路径.</returns>
    private static string? GetPathFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            return uri.AbsolutePath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 把本次抓到的接口写入跨页索引.
    /// </summary>
    /// <param name="result">爬取结果.</param>
    /// <returns>任务.</returns>
    private async Task AppendApiIndexAsync(CrawlResult result)
    {
        var captured = ExtractCapturedResponses(result);
        if (captured.Count == 0)
        {
            return;
        }

        var pageUrl = result.Request.Url;
        var capturedAt = result.ProcessedAt == default ? DateTime.UtcNow : result.ProcessedAt;
        var lines = new List<string>(captured.Count);

        foreach (var item in captured)
        {
            if (string.IsNullOrWhiteSpace(item.Url))
            {
                continue;
            }

            var entry = new ApiResponseIndexEntry
            {
                PageUrl = pageUrl,
                ApiUrl = item.Url,
                StatusCode = item.StatusCode,
                ContentType = item.ContentType,
                OriginalLength = item.OriginalLength,
                IsTruncated = item.IsTruncated,
                BodySnippet = ApiResponseIndexFactory.BuildSnippet(item.Body),
                CapturedAt = capturedAt,
            };

            this.apiIndex[BuildApiIndexKey(entry)] = entry;
            lines.Add(JsonConvert.SerializeObject(entry));
        }

        if (lines.Count == 0)
        {
            return;
        }

        await this.EnsureDirectoriesForApiIndexAsync().ConfigureAwait(false);

        lock (this.apiIndexFileLock)
        {
            File.AppendAllText(this.apiIndexPath, string.Join(Environment.NewLine, lines) + Environment.NewLine, Encoding.UTF8);
        }

        if (Interlocked.Add(ref this.apiIndexAppendedLines, lines.Count) >= ApiIndexCompactThreshold)
        {
            await this.CompactApiIndexAsync().ConfigureAwait(false);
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
        await this.EnsureApiIndexLoadedAsync(cancellationToken).ConfigureAwait(false);

        var take = Math.Clamp(limit <= 0 ? 50 : limit, 1, 500);
        var keyword = query?.Trim();

        IEnumerable<ApiResponseIndexEntry> items = this.apiIndex.Values;

        if (!string.IsNullOrEmpty(keyword))
        {
            items = items.Where(e =>
                e.ApiUrl.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                e.PageUrl.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                e.BodySnippet.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(pageHost))
        {
            var host = pageHost.Trim();
            items = items.Where(e => GetHostOrEmpty(e.PageUrl).Equals(host, StringComparison.OrdinalIgnoreCase));
        }

        return items
            .OrderByDescending(e => e.CapturedAt)
            .ThenBy(e => e.ApiUrl, StringComparer.Ordinal)
            .Take(take)
            .ToList();
    }

    /// <summary>
    /// 用磁盘上的 content 文件重建整份接口索引.
    /// </summary>
    /// <remarks>
    /// 索引是派生数据：早于 BodySnippet 写入的旧行没有摘要，无法按内容检索；
    /// 索引文件被手工删掉或压缩中断时也需要重建。这里只扫 content 目录，不重新抓取.
    /// </remarks>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>重建后的条目数.</returns>
    public async Task<int> RebuildApiIndexAsync(CancellationToken cancellationToken = default)
    {
        return await this.RebuildApiIndexAsync(null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> RebuildApiIndexAsync(ApiIndexPruneOptions? retention, CancellationToken cancellationToken = default)
    {
        await this.EnsureApiIndexLoadedAsync(cancellationToken).ConfigureAwait(false);

        var entries = new Dictionary<string, ApiResponseIndexEntry>(StringComparer.Ordinal);
        var files = Directory.Exists(this.contentDirectory)
            ? Directory.GetFiles(this.contentDirectory, "*.json", SearchOption.AllDirectories)
            : Array.Empty<string>();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                var root = JObject.Parse(json);
                var pageUrl = root.GetValue("Url", StringComparison.OrdinalIgnoreCase)?.Value<string>();
                if (string.IsNullOrWhiteSpace(pageUrl))
                {
                    continue;
                }

                var capturedAt = root.GetValue("DownloadedAt", StringComparison.OrdinalIgnoreCase)?.Value<DateTime>() ?? default;
                var content = root.GetValue("Content", StringComparison.OrdinalIgnoreCase) as JObject;
                var extracted = content?.GetValue("ExtractedData", StringComparison.OrdinalIgnoreCase) as JObject;
                if (extracted?.GetValue("apiResponses", StringComparison.OrdinalIgnoreCase) is not JArray array)
                {
                    continue;
                }

                foreach (var entry in ApiResponseIndexFactory.CreateEntries(pageUrl!, capturedAt, array))
                {
                    // 同页同接口只留最后写入的一条，和追加路径保持一致的覆盖语义
                    entries[BuildApiIndexKey(entry)] = entry;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException or ArgumentException)
            {
                this.logger.LogWarning(ex, "Failed to rebuild API index from {File}", file);
            }
        }

        await this.EnsureDirectoriesForApiIndexAsync().ConfigureAwait(false);

        // 重建也走保留策略，否则刚清掉的条目会被下一次回填全部恢复
        var kept = ApiIndexRetentionFilter.Apply(entries.Values, retention);

        if (retention?.DryRun == true)
        {
            this.logger.LogInformation(
                "API response index rebuild dry run: {Kept} of {Total} entries would be written",
                kept.Count,
                entries.Count);
            return kept.Count;
        }

        var lines = kept
            .OrderBy(e => e.CapturedAt)
            .ThenBy(e => e.PageUrl, StringComparer.Ordinal)
            .ThenBy(e => e.ApiUrl, StringComparer.Ordinal)
            .Select(JsonConvert.SerializeObject)
            .ToList();

        var payload = lines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, lines) + Environment.NewLine;
        var tempPath = this.apiIndexPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, payload, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        // 先落临时文件再整体替换，中途退出也不会留下半份索引
        lock (this.apiIndexFileLock)
        {
            File.Move(tempPath, this.apiIndexPath, true);
            this.apiIndex.Clear();
            foreach (var entry in kept)
            {
                this.apiIndex[BuildApiIndexKey(entry)] = entry;
            }

            Interlocked.Exchange(ref this.apiIndexAppendedLines, 0);
        }

        this.logger.LogInformation(
            "API response index rebuilt: {Count} of {Total} entries from {Files} files",
            kept.Count,
            entries.Count,
            files.Length);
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

        await this.EnsureApiIndexLoadedAsync(cancellationToken).ConfigureAwait(false);

        var cutoff = options.CutoffUtc.Kind == DateTimeKind.Utc
            ? options.CutoffUtc
            : options.CutoffUtc.ToUniversalTime();

        var all = this.apiIndex.Values.ToList();
        var kept = all
            .Where(e => e.CapturedAt >= cutoff)
            .OrderByDescending(e => e.CapturedAt)
            .ThenBy(e => e.ApiUrl, StringComparer.Ordinal)
            .ToList();

        if (options.MaxEntries > 0 && kept.Count > options.MaxEntries)
        {
            kept = kept.Take(options.MaxEntries).ToList();
        }

        var removed = all.Count - kept.Count;
        if (removed <= 0)
        {
            return 0;
        }

        if (options.DryRun)
        {
            return removed;
        }

        var lines = kept
            .OrderBy(e => e.CapturedAt)
            .ThenBy(e => e.PageUrl, StringComparer.Ordinal)
            .ThenBy(e => e.ApiUrl, StringComparer.Ordinal)
            .Select(JsonConvert.SerializeObject)
            .ToList();

        var payload = lines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, lines) + Environment.NewLine;
        var tempPath = this.apiIndexPath + ".tmp";

        await this.EnsureDirectoriesForApiIndexAsync().ConfigureAwait(false);
        await File.WriteAllTextAsync(tempPath, payload, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        lock (this.apiIndexFileLock)
        {
            File.Move(tempPath, this.apiIndexPath, true);

            this.apiIndex.Clear();
            foreach (var entry in kept)
            {
                this.apiIndex[BuildApiIndexKey(entry)] = entry;
            }

            Interlocked.Exchange(ref this.apiIndexAppendedLines, 0);
        }

        this.logger.LogInformation(
            "API response index pruned: removed {Removed}, kept {Kept} (cutoff {Cutoff:o}, max {Max})",
            removed,
            kept.Count,
            cutoff,
            options.MaxEntries);

        return removed;
    }

    /// <summary>
    /// 从解析结果里取出捕获的接口列表（形态归一由 ApiResponseIndexFactory 负责）.
    /// </summary>
    /// <param name="result">爬取结果.</param>
    /// <returns>接口列表.</returns>
    private static List<CapturedApiResponse> ExtractCapturedResponses(CrawlResult result)
        => ApiResponseIndexFactory.Extract(result);

    /// <summary>
    /// 首次检索时把索引文件读进内存.
    /// </summary>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>任务.</returns>
    private async Task EnsureApiIndexLoadedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref this.apiIndexReady) == 1)
        {
            return;
        }

        await this.apiIndexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.apiIndexReady == 1)
            {
                return;
            }

            if (File.Exists(this.apiIndexPath))
            {
                var lines = await File.ReadAllLinesAsync(this.apiIndexPath, cancellationToken).ConfigureAwait(false);
                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        var entry = JsonConvert.DeserializeObject<ApiResponseIndexEntry>(line);
                        if (entry != null)
                        {
                            this.apiIndex[BuildApiIndexKey(entry)] = entry;
                        }
                    }
                    catch (JsonException)
                    {
                        // 单行坏了（写入中途断电等）跳过，不要让整份索引不可用
                    }
                }
            }

            Volatile.Write(ref this.apiIndexReady, 1);
        }
        finally
        {
            this.apiIndexGate.Release();
        }
    }

    /// <summary>
    /// 重写索引文件，去掉被覆盖的重复行.
    /// </summary>
    /// <returns>任务.</returns>
    private async Task CompactApiIndexAsync()
    {
        List<string> lines;
        lock (this.apiIndexFileLock)
        {
            lines = this.apiIndex.Values.Select(JsonConvert.SerializeObject).ToList();
            File.WriteAllText(this.apiIndexPath, string.Join(Environment.NewLine, lines) + Environment.NewLine, Encoding.UTF8);
            Interlocked.Exchange(ref this.apiIndexAppendedLines, 0);
        }

        await Task.CompletedTask.ConfigureAwait(false);
        this.logger.LogInformation("API response index compacted to {Count} entries", lines.Count);
    }

    /// <summary>
    /// 确保 metadata 目录存在（构造时已建，这里兜底运行期被删的情况）.
    /// </summary>
    /// <returns>任务.</returns>
    private Task EnsureDirectoriesForApiIndexAsync()
    {
        Directory.CreateDirectory(this.metadataDirectory);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 索引键：同一页面重复抓到同一接口时只保留最新一条.
    /// </summary>
    /// <param name="entry">索引条目.</param>
    /// <returns>键.</returns>
    private static string BuildApiIndexKey(ApiResponseIndexEntry entry)
    {
        return entry.PageUrl + "\u001f" + entry.ApiUrl;
    }

    /// <summary>
    /// 取 URL 的 host，取不到时返回空串.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>host.</returns>
    private static string GetHostOrEmpty(string url)
    {
        try
        {
            return new Uri(url).Host;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 保存爬取内容到文件系统.
    /// </summary>
    /// <param name="filePath">文件路径.</param>
    /// <param name="result">爬取结果.</param>
    /// <returns>任务.</returns>
    private async Task SaveContentAsync(string filePath, CrawlResult result)
    {
        var contentInfo = new ContentFile
        {
            Url = result.Request.Url,
            DownloadedAt = result.ProcessedAt,
            Metadata = new ContentMetadata
            {
                StatusCode = result.DownloadResult.StatusCode,
                ContentType = result.DownloadResult.ContentType,
                DownloadTimeMs = result.DownloadResult.DownloadTimeMs,
                ContentLength = result.DownloadResult.ContentLength,
                LinksFound = result.ParseResult?.Links?.Count ?? 0,
                IsSuccess = result.DownloadResult.IsSuccess,
                IsContentInsufficient = result.DownloadResult.ContentQuality == ContentQuality.ShellOnly,
                ErrorMessage = result.DownloadResult.ErrorMessage,
                ErrorType = result.DownloadResult.ErrorType,
                FinalUrl = result.DownloadResult.FinalUrl,
            },
            Content = new ContentPayload
            {
                Html = result.DownloadResult.Content,
                RawData = result.DownloadResult.RawData is { Length: > 0 }
                    ? Convert.ToBase64String(result.DownloadResult.RawData)
                    : null,
                // 大文件/二进制已经由下载器落到 blobs，这里只留引用，避免再复制一份
                ContentFile = result.DownloadResult.ContentFile,
                ContentSha256 = result.DownloadResult.ContentSha256,
                IsTruncated = result.DownloadResult.IsTruncated,
                ExtractedData = result.ParseResult?.ExtractedData,
                Links = result.ParseResult?.Links,
                // 标题、正文、图片此前没有落盘，读回来全是空值
                Title = result.ParseResult?.Title ?? string.Empty,
                TextContent = result.ParseResult?.TextContent ?? string.Empty,
                Images = result.ParseResult?.Images,
            },
        };

        var json = JsonConvert.SerializeObject(contentInfo, this.jsonSettings);
        await WriteAtomicAsync(filePath, json).ConfigureAwait(false);
    }

    /// <summary>
    /// 原子写文件：先写同目录临时文件，再改名覆盖目标。
    /// 直接 File.WriteAllText 覆盖正式文件时，进程被杀或磁盘写满会在目标路径留下半截 JSON，
    /// 这种记录事后无法与「字段本来为空」区分（见引用集完整性闸的盲区）。
    /// </summary>
    /// <param name="filePath">目标文件路径.</param>
    /// <param name="payload">文件内容.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>任务.</returns>
    private static async Task WriteAtomicAsync(string filePath, string payload, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 临时文件名带进程号与 GUID：同一路径并发写（批量保存 4 路）不会互相踩临时文件
        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}{TempSuffix}";

        try
        {
            // 不做 fsync：本机 200 次 20KB 记录实测 direct 15~17ms / tmp+move 23.7~24.3ms / tmp+fsync+move 87~88ms，
            // fsync 让单条写入贵到 3.6 倍，而它只多挡住"断电"这一种情况——那一步的文件系统语义靠这里保证不了。
            // 这里要挡的是进程被杀/崩溃，rename 已足够；断电留下的 0 字节文件会被引用集闸判成读失败。
            await File.WriteAllTextAsync(tempPath, payload, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// 删除文件，失败只吞掉：用于清理临时文件，不能让清理动作本身打断主流程.
    /// </summary>
    /// <param name="path">文件路径.</param>
    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 清理上次进程留下的临时文件（崩溃/强杀时 tmp 已写完但还没改名）。
    /// 只删 *.tmp；跳过目录联接与符号链接，避免顺着链接删到别处.
    /// </summary>
    /// <returns>删除的文件数.</returns>
    private int CleanupStaleTempFiles()
    {
        var removed = 0;

        // RecurseSubdirectories 默认会跟进 reparse point：显式跳过，清理只在自己的目录树内生效
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };

        foreach (var directory in new[] { this.contentDirectory, this.metadataDirectory })
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory, "*" + TempSuffix, options);
            }
            catch (IOException ex)
            {
                this.logger.LogWarning(ex, "Failed to enumerate stale temp files under {Directory}", directory);
                continue;
            }

            foreach (var file in files)
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    this.logger.LogWarning(ex, "Failed to delete stale temp file {File}", file);
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// 获取内容文件路径.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>文件路径.</returns>
    private string GetContentFilePath(string url)
    {
        var uri = new Uri(url);
        var host = uri.Host.Replace('.', '_');
        var path = uri.AbsolutePath.Replace('/', '_').Trim('_');

        if (string.IsNullOrEmpty(path))
        {
            path = "index";
        }

        // 限制文件名长度
        if (path.Length > 100)
        {
            path = path[..100];
        }

        // 文件名由 URL 决定：同一 URL 重复抓取覆盖同一文件，而不是每次生成新 GUID 文件
        var fileName = $"{host}_{path}_{ComputeUrlHash(url)}.json";
        return Path.Combine(this.contentDirectory, fileName);
    }

    /// <summary>
    /// 计算 URL 的短哈希，用于内容文件与状态文件命名.
    /// </summary>
    /// <param name="url">目标 URL.</param>
    /// <returns>16 位小写十六进制串.</returns>
    private static string ComputeUrlHash(string url)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexStringLower(bytes)[..16];
    }

    /// <summary>
    /// 确保目录存在.
    /// </summary>
    private void EnsureDirectories()
    {
        Directory.CreateDirectory(this.contentDirectory);
        Directory.CreateDirectory(this.metadataDirectory);
        Directory.CreateDirectory(Path.Combine(this.metadataDirectory, "crawl_states"));
        Directory.CreateDirectory(Path.Combine(this.metadataDirectory, "url_states"));
    }

    /// <summary>
    /// 反序列化爬取结果.
    /// </summary>
    /// <param name="json">JSON字符串.</param>
    /// <returns>爬取结果.</returns>
    private CrawlResult? DeserializeCrawlResult(string json)
    {
        try
        {
            // 用强类型 DTO 反序列化：原来的 dynamic 版本在字段缺失时会静默得到 null，且取 RawData 这类值很容易绑定失败
            var contentInfo = JsonConvert.DeserializeObject<ContentFile>(json);
            if (contentInfo == null)
            {
                return null;
            }

            return new CrawlResult
            {
                Request = new CrawlRequest { Url = contentInfo.Url },
                ProcessedAt = contentInfo.DownloadedAt,
                DownloadResult = new DownloadResult
                {
                    Url = contentInfo.Url,
                    FinalUrl = contentInfo.Metadata.FinalUrl ?? string.Empty,
                    Content = contentInfo.Content.Html ?? string.Empty,
                    RawData = DecodeRawData(contentInfo.Content.RawData),
                    ContentFile = contentInfo.Content.ContentFile ?? string.Empty,
                    ContentSha256 = contentInfo.Content.ContentSha256 ?? string.Empty,
                    ContentLength = contentInfo.Metadata.ContentLength,
                    IsTruncated = contentInfo.Content.IsTruncated,
                    ContentType = contentInfo.Metadata.ContentType ?? string.Empty,
                    StatusCode = contentInfo.Metadata.StatusCode,
                    DownloadTimeMs = contentInfo.Metadata.DownloadTimeMs,
                    IsSuccess = contentInfo.Metadata.IsSuccess,
                    ContentQuality = contentInfo.Metadata.IsContentInsufficient ? ContentQuality.ShellOnly : ContentQuality.Normal,
                    ErrorMessage = contentInfo.Metadata.ErrorMessage ?? string.Empty,
                },
                ParseResult = new ParseResult
                {
                    Title = contentInfo.Content.Title ?? string.Empty,
                    TextContent = contentInfo.Content.TextContent ?? string.Empty,
                    Images = contentInfo.Content.Images ?? [],
                    Links = contentInfo.Content.Links ?? [],
                    ExtractedData = contentInfo.Content.ExtractedData ?? [],
                },
            };
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to deserialize crawl result");
            return null;
        }
    }

    /// <summary>
    /// 把落盘的 Base64 原始字节还原.
    /// </summary>
    /// <param name="rawData">Base64 字符串.</param>
    /// <returns>原始字节，缺失或格式非法时返回空数组.</returns>
    private static byte[] DecodeRawData(string? rawData)
    {
        if (string.IsNullOrEmpty(rawData))
        {
            return [];
        }

        try
        {
            return Convert.FromBase64String(rawData);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    /// <summary>
    /// 内容文件的落盘结构.
    /// </summary>
    private sealed class ContentFile
    {
        public string Url { get; set; } = string.Empty;

        public DateTime DownloadedAt { get; set; }

        public ContentMetadata Metadata { get; set; } = new();

        public ContentPayload Content { get; set; } = new();
    }

    /// <summary>
    /// 内容文件的下载元信息.
    /// </summary>
    private sealed class ContentMetadata
    {
        public int StatusCode { get; set; }

        public string ContentType { get; set; } = string.Empty;

        public long DownloadTimeMs { get; set; }

        public long ContentLength { get; set; }

        public int LinksFound { get; set; }

        /// <summary>
        /// Gets or sets 是否成功；不落盘的话读回来永远是 false，监控页会把成功记录也算成错误.
        /// </summary>
        public bool IsSuccess { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether 内容只有空壳（该渲染但没渲染出来），统计时单独计数.
        /// </summary>
        public bool IsContentInsufficient { get; set; }

        /// <summary>
        /// Gets or sets 失败原因.
        /// </summary>
        public string? ErrorMessage { get; set; }

        /// <summary>
        /// Gets or sets 下载器给出的错误类型（可空）.
        /// </summary>
        /// <remarks>
        /// 旧数据没有这个键，反序列化得到 null，读侧回落按状态码分类，
        /// 行为与升级前一致 —— 不会把老记录归错类。
        /// </remarks>
        public string? ErrorType { get; set; }

        /// <summary>
        /// Gets or sets 跟随重定向后实际落地的地址.
        /// </summary>
        /// <remarks>
        /// 第 80 项：不落盘的话，<c>DownloadResult.FinalUrl</c> 只在下载当次的内存结果里有值，
        /// 一旦经过存储读回来就是空 —— 面板、导出、解析回溯全都看不到真实地址。
        /// 旧数据没有这个键，反序列化得到 null，读侧按空串处理。
        /// </remarks>
        public string? FinalUrl { get; set; }
    }

    /// <summary>
    /// 内容文件正文部分.
    /// </summary>
    private sealed class ContentPayload
    {
        public string Html { get; set; } = string.Empty;

        public string? RawData { get; set; }

        /// <summary>
        /// Gets or sets 内容块相对路径（大文件走 blobs，不再重复存字节）.
        /// </summary>
        public string? ContentFile { get; set; }

        /// <summary>
        /// Gets or sets 内容块 SHA-256.
        /// </summary>
        public string? ContentSha256 { get; set; }

        /// <summary>
        /// Gets or sets 是否因超限被截断.
        /// </summary>
        public bool IsTruncated { get; set; }

        public Dictionary<string, object>? ExtractedData { get; set; }

        public List<string>? Links { get; set; }

        public string Title { get; set; } = string.Empty;

        public string TextContent { get; set; } = string.Empty;

        public List<string>? Images { get; set; }
    }

    /// <summary>
    /// 获取URL状态文件路径.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>文件路径.</returns>
    private string GetUrlStateFilePath(string url)
    {
        var urlHash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(url)));
        return Path.Combine(this.metadataDirectory, "url_states", $"{urlHash}.json");
    }

    /// <summary>
    /// 递归删除目录.
    /// </summary>
    /// <param name="directoryPath">目录路径.</param>
    /// <returns>任务.</returns>
    private async Task DeleteDirectoryRecursiveAsync(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        // 先删除所有文件
        var files = Directory.GetFiles(directoryPath, "*", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
                await Task.Delay(1); // 稍微延迟以避免文件系统压力
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to delete file: {File}", file);
            }
        }

        // 然后删除所有目录（从最深的开始）
        var directories = Directory.GetDirectories(directoryPath, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.Length);

        foreach (var dir in directories)
        {
            try
            {
                Directory.Delete(dir, false);
                await Task.Delay(1);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Failed to delete directory: {Directory}", dir);
            }
        }

        // 最后删除根目录
        try
        {
            Directory.Delete(directoryPath, false);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to delete root directory: {Directory}", directoryPath);
        }
    }

    /// <summary>
    /// 创建ZIP备份.
    /// </summary>
    /// <param name="zipFilePath">ZIP文件路径.</param>
    /// <returns>任务.</returns>
    private async Task CreateZipBackupAsync(string zipFilePath)
    {
        // 注意：这里需要引用 System.IO.Compression 命名空间
        // 在项目中添加对 System.IO.Compression.FileSystem 的引用（如果使用 .NET Framework）
        // 对于 .NET Core/5+，使用 System.IO.Compression.ZipFile
        try
        {
            // 检查是否已存在备份文件，如果存在则删除
            if (File.Exists(zipFilePath))
            {
                File.Delete(zipFilePath);
            }

            // 使用 System.IO.Compression.ZipFile 创建压缩包
            System.IO.Compression.ZipFile.CreateFromDirectory(this.baseDirectory, zipFilePath, System.IO.Compression.CompressionLevel.Optimal, false);

            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to create ZIP backup: {ZipFilePath}", zipFilePath);
            throw;
        }
    }

    /// <summary>
    /// 复制目录.
    /// </summary>
    /// <param name="sourceDir">源目录.</param>
    /// <param name="destinationDir">目标目录.</param>
    /// <returns>任务.</returns>
    private async Task CopyDirectoryAsync(string sourceDir, string destinationDir)
    {
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"Source directory not found: {sourceDir}");
        }

        // 创建目标目录
        if (!Directory.Exists(destinationDir))
        {
            Directory.CreateDirectory(destinationDir);
        }

        // 复制所有文件
        var files = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            var relativePath = Path.GetRelativePath(sourceDir, file);
            var destFile = Path.Combine(destinationDir, relativePath);

            // 确保目标目录存在
            var destDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            File.Copy(file, destFile, true);

            // 添加小延迟以避免文件系统压力
            await Task.Delay(1);
        }

        this.logger.LogDebug("Copied {FileCount} files from {SourceDir} to {DestinationDir}", files.Length, sourceDir, destinationDir);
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
            var statsFile = Path.Combine(this.metadataDirectory, "statistics.json");
            var content = JsonConvert.SerializeObject(statistics, Formatting.Indented, this.jsonSettings);
            await WriteAtomicAsync(statsFile, content).ConfigureAwait(false);
            this.logger.LogDebug("Statistics saved to file: {StatsFile}", statsFile);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to save statistics to file");
            throw;
        }
    }
}