using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerStorage;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Storage;

/// <summary>
/// FileSystemStorage 行为测试。之前这个后端没有任何测试，而它的文件名里带 Guid，
/// 同一 URL 每抓一次就多一个文件；域名查询又拿带点的域名去匹配下划线命名的文件。这里逐条钉住修复后的行为。
/// </summary>
public sealed class FileSystemStorageTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"crawler-fs-{Guid.NewGuid():N}");
    private FileSystemStorage storage = null!;

    public Task InitializeAsync()
    {
        this.storage = new FileSystemStorage(this.root, null);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try
        {
            if (Directory.Exists(this.root))
            {
                Directory.Delete(this.root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task SaveSameUrlTwice_KeepsOneContentFile()
    {
        await this.storage.SaveAsync(BuildResult("https://example.com/a"));
        await this.storage.SaveAsync(BuildResult("https://example.com/a"));

        Assert.Equal(1, CountContentFiles());
        Assert.Equal(1L, await this.storage.GetTotalCountAsync());
    }

    [Fact]
    public async Task GetByUrlAsync_ReturnsSavedResult()
    {
        await this.storage.SaveAsync(BuildResult("https://example.com/b?x=1"));

        var loaded = await this.storage.GetByUrlAsync("https://example.com/b?x=1");

        Assert.NotNull(loaded);
        Assert.Equal("https://example.com/b?x=1", loaded!.Request.Url);
        Assert.Equal("ok", loaded.ParseResult.TextContent);
    }

    [Fact]
    public async Task GetByDomainAsync_MatchesHostWithDots()
    {
        await this.storage.SaveAsync(BuildResult("https://news.example.com/1"));
        await this.storage.SaveAsync(BuildResult("https://other.org/2"));

        var results = (await this.storage.GetByDomainAsync("news.example.com")).ToList();

        Assert.Single(results);
        Assert.Equal("https://news.example.com/1", results[0].Request.Url);
    }

    [Fact]
    public async Task BatchSave_WritesAllAndStoresRealQueuedAt()
    {
        var queuedAt = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var results = Enumerable.Range(0, 10)
            .Select(i => BuildResult($"https://example.com/p/{i}", queuedAt))
            .ToList();

        await this.storage.BatchSaveAsync(results);

        Assert.Equal(10L, await this.storage.GetTotalCountAsync());

        var state = await this.storage.GetUrlStateAsync("https://example.com/p/3");
        Assert.NotNull(state);
        Assert.Equal(queuedAt, state!.DiscoveredAt);
    }

    [Fact]
    public async Task DeleteAsync_RemovesContentAndUrlState()
    {
        await this.storage.SaveAsync(BuildResult("https://example.com/gone"));

        var deleted = await this.storage.DeleteAsync("https://example.com/gone");

        Assert.True(deleted);
        Assert.Equal(0, CountContentFiles());
        Assert.Null(await this.storage.GetUrlStateAsync("https://example.com/gone"));
    }

    [Fact]
    public async Task GetStatisticsAsync_IgnoresRunSnapshotWrittenByEngine()
    {
        await this.storage.BatchSaveAsync([
            BuildResult("https://example.com/snap1"),
            BuildResult("https://example.com/snap2"),
        ]);

        // 引擎统计的是"本轮处理了几条"：库里 2 条、本轮 1 条时不能把总数报成 1
        await this.storage.SaveStatisticsAsync(new CrawlStatistics { TotalUrlsProcessed = 1, TotalDownloadSize = 10 });

        var stats = await this.storage.GetStatisticsAsync();

        Assert.Equal(2L, stats.TotalUrlsProcessed);

        // 快照里写的是 10 字节，但记录本身的 ContentLength 没填（0）：返回的是磁盘口径，不是快照口径
        Assert.Equal(0L, stats.TotalDownloadSize);
    }

    [Fact]
    public async Task GetStatisticsAsync_AfterDeleteReflectsDisk()
    {
        await this.storage.BatchSaveAsync([
            BuildResult("https://example.com/del1"),
            BuildResult("https://example.com/del2"),
        ]);
        await this.storage.SaveStatisticsAsync(new CrawlStatistics { TotalUrlsProcessed = 2 });

        await this.storage.DeleteAsync("https://example.com/del2");

        var stats = await this.storage.GetStatisticsAsync();

        Assert.Equal(1L, stats.TotalUrlsProcessed);
        Assert.Equal(1L, stats.SuccessCount);
    }

    [Fact]
    public async Task GetStatisticsAsync_CountsAnalyzedFilesAverage()
    {
        await this.storage.BatchSaveAsync([
            BuildResult("https://example.com/st1"),
            BuildResult("https://example.com/st2"),
        ]);

        var stats = await this.storage.GetStatisticsAsync();

        Assert.Equal(2L, stats.TotalUrlsProcessed);
        Assert.Equal(2L, stats.SuccessCount);
        Assert.Equal(0L, stats.ErrorCount);
        Assert.Equal(5d, stats.AverageDownloadTimeMs, 3);
        Assert.Contains("example.com", stats.DomainStats.Keys);
    }

    [Fact]
    public async Task GetReferencedContentFilesAsync_ReturnsOnlyRecordedBlobPaths()
    {
        var withBlob = BuildResult("https://example.com/blob");
        withBlob.DownloadResult.ContentFile = "ab/abcdef.html";
        var inlineOnly = BuildResult("https://example.com/inline");
        inlineOnly.DownloadResult.ContentFile = string.Empty;

        await this.storage.BatchSaveAsync([withBlob, inlineOnly]);

        var referenced = await this.storage.GetReferencedContentFilesAsync();

        Assert.Equal(["ab/abcdef.html"], referenced);
    }

    [Fact]
    public async Task CollectReferenceSetAsync_CountsUnreadableRecords()
    {
        var withBlob = BuildResult("https://example.com/ok");
        withBlob.DownloadResult.ContentFile = "ab/abcdef.html";
        await this.storage.BatchSaveAsync([withBlob]);

        // 人为放一个坏 JSON：解析会抛异常，这一条记录的引用就读不出来
        var contentDir = Path.Combine(this.root, "content");
        var broken = Path.Combine(contentDir, "broken-record.json");
        await File.WriteAllTextAsync(broken, "{ this is not json");

        var snapshot = await this.storage.CollectReferenceSetAsync();

        Assert.Equal(2, snapshot.RecordsScanned);
        Assert.Equal(1, snapshot.RecordsUnreadable);
        Assert.False(snapshot.IsComplete);
        Assert.Contains("ab/abcdef.html", snapshot.Paths);
        Assert.Single(snapshot.Errors);
        Assert.Contains("broken-record.json", snapshot.Errors[0]);
    }

    [Fact]
    public async Task CollectReferenceSetAsync_AllReadable_IsComplete()
    {
        var withBlob = BuildResult("https://example.com/ok");
        withBlob.DownloadResult.ContentFile = "ab/abcdef.html";
        await this.storage.BatchSaveAsync([withBlob, BuildResult("https://example.com/inline")]);

        var snapshot = await this.storage.CollectReferenceSetAsync();

        Assert.Equal(2, snapshot.RecordsScanned);
        Assert.Equal(0, snapshot.RecordsUnreadable);
        Assert.True(snapshot.IsComplete);
        Assert.Empty(snapshot.Errors);
    }

    [Fact]
    public async Task SaveAsync_LeavesNoTempFileBehind()
    {
        await this.storage.SaveAsync(BuildResult("https://example.com/atomic"));
        await this.storage.SaveUrlStateAsync(new UrlState
        {
            Url = "https://example.com/atomic",
            DiscoveredAt = DateTime.UtcNow,
        });
        await this.storage.SaveStatisticsAsync(new CrawlStatistics());

        Assert.Empty(FindTempFiles());
        Assert.Equal(1, CountContentFiles());
    }

    [Fact]
    public async Task SaveAsync_WhenTargetCannotBeReplaced_KeepsOldContentAndCleansTemp()
    {
        var url = "https://example.com/locked";
        await this.storage.SaveAsync(BuildResult(url));

        var contentFile = Directory.GetFiles(Path.Combine(this.root, "content"), "*.json").Single();
        var original = await File.ReadAllTextAsync(contentFile);

        // 把目标文件按住不放（只允许读），改名覆盖必然失败：模拟"替换这一步失败"
        using var hold = new FileStream(contentFile, FileMode.Open, FileAccess.Read, FileShare.Read);

        // Windows 在目标被独占打开时抛 UnauthorizedAccessException，其它情况抛 IOException，两种都算替换失败
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => this.storage.SaveAsync(BuildResult(url)));
        Assert.True(failure is IOException or UnauthorizedAccessException, $"unexpected: {failure.GetType().Name}");

        Assert.Equal(original, await File.ReadAllTextAsync(contentFile));
        Assert.Empty(FindTempFiles());
    }

    [Fact]
    public async Task InitializeAsync_RemovesStaleTempFilesButKeepsRecords()
    {
        var url = "https://example.com/kept";
        await this.storage.SaveAsync(BuildResult(url));

        // 模拟上次进程被杀：内容写在临时文件里，还没改名
        var contentDir = Path.Combine(this.root, "content");
        var metadataDir = Path.Combine(this.root, "metadata");
        await File.WriteAllTextAsync(Path.Combine(contentDir, "half-written.json.999.deadbeef.tmp"), "{ half");
        await File.WriteAllTextAsync(Path.Combine(metadataDir, "statistics.json.999.deadbeef.tmp"), "{ half");

        await this.storage.InitializeAsync();

        Assert.Empty(FindTempFiles());
        Assert.Equal(1, CountContentFiles());

        var restored = await this.storage.GetByUrlAsync(url);
        Assert.NotNull(restored);
    }

    [Fact]
    public async Task ClearRawDataAsync_ReturnsAffectedUrlsAndLeavesOthersAlone()
    {
        var old1 = BuildResult("https://example.com/old1");
        var old2 = BuildResult("https://example.com/old2");
        var fresh = BuildResult("https://example.com/fresh");
        old1.ProcessedAt = DateTime.UtcNow.AddDays(-10);
        old2.ProcessedAt = DateTime.UtcNow.AddDays(-9);
        fresh.ProcessedAt = DateTime.UtcNow;
        await this.storage.BatchSaveAsync([old1, old2, fresh]);

        var result = await this.storage.ClearRawDataAsync(new RawDataCleanupOptions
        {
            CutoffUtc = DateTime.UtcNow.AddDays(-5),
            DryRun = false,
        });

        Assert.Equal(3, result.Scanned);
        Assert.Equal(2, result.Eligible);
        Assert.Equal(2, result.Cleared);
        Assert.Equal(["https://example.com/old1", "https://example.com/old2"], result.AffectedUrls);

        // 明细要和磁盘一致：被点名的两条 RawData 已空，没被点名的那条原样保留
        // 注意读回来是空数组而不是 null：JSON 里字段被 NullValueHandling 忽略，反序列化补成空数组
        Assert.True((await this.storage.GetByUrlAsync("https://example.com/old1"))!.DownloadResult.RawData is null or { Length: 0 });
        Assert.True((await this.storage.GetByUrlAsync("https://example.com/old2"))!.DownloadResult.RawData is null or { Length: 0 });
        Assert.NotEmpty((await this.storage.GetByUrlAsync("https://example.com/fresh"))!.DownloadResult.RawData);
    }

    [Fact]
    public async Task ClearRawDataAsync_DryRun_ListsWouldBeAffectedWithoutTouching()
    {
        await this.storage.SaveAsync(BuildResult("https://example.com/dry"));

        var result = await this.storage.ClearRawDataAsync(new RawDataCleanupOptions { DryRun = true });

        Assert.Equal(0, result.Cleared);
        Assert.Equal(["https://example.com/dry"], result.AffectedUrls);
        Assert.NotNull((await this.storage.GetByUrlAsync("https://example.com/dry"))!.DownloadResult.RawData);
    }

    [Fact]
    public async Task ClearRawDataAsync_AffectedUrlsAreCappedButClearedCountIsNot()
    {
        var total = RawDataCleanupResult.MaxAffectedUrls + 5;
        var results = Enumerable.Range(0, total)
            .Select(i =>
            {
                var r = BuildResult($"https://example.com/cap{i}");
                r.ProcessedAt = DateTime.UtcNow.AddMinutes(-i);
                return r;
            })
            .ToList();
        await this.storage.BatchSaveAsync(results);

        var result = await this.storage.ClearRawDataAsync(new RawDataCleanupOptions { DryRun = false });

        Assert.Equal(total, result.Cleared);
        Assert.Equal(RawDataCleanupResult.MaxAffectedUrls, result.AffectedUrls.Count);
    }

    [Fact]
    public async Task ClearRawDataAsync_ReportsRemainingWhenCappedByMaxRecords()
    {
        var total = 12;
        var results = Enumerable.Range(0, total)
            .Select(i =>
            {
                var r = BuildResult($"https://example.com/behind{i}");
                r.ProcessedAt = DateTime.UtcNow.AddDays(-10).AddMinutes(i);
                return r;
            })
            .ToList();
        await this.storage.BatchSaveAsync(results);

        var first = await this.storage.ClearRawDataAsync(new RawDataCleanupOptions { MaxRecords = 5, DryRun = false });

        Assert.Equal(12, first.Eligible);
        Assert.Equal(5, first.Selected);
        Assert.Equal(5, first.Cleared);

        // 落后 7 条：这就是"保留策略还没落地"的直接证据
        Assert.Equal(7, first.Remaining);

        var second = await this.storage.ClearRawDataAsync(new RawDataCleanupOptions { MaxRecords = 0, DryRun = false });

        Assert.Equal(7, second.Eligible);
        Assert.Equal(7, second.Cleared);
        Assert.Equal(0, second.Remaining);
    }

    [Fact]
    public async Task ClearRawDataAsync_DryRun_RemainingEqualsEligible()
    {
        var d1 = BuildResult("https://example.com/d1");
        var d2 = BuildResult("https://example.com/d2");
        d1.ProcessedAt = DateTime.UtcNow.AddDays(-10);
        d2.ProcessedAt = DateTime.UtcNow.AddDays(-10);
        await this.storage.BatchSaveAsync([d1, d2]);

        var result = await this.storage.ClearRawDataAsync(new RawDataCleanupOptions { MaxRecords = 1, DryRun = true });

        Assert.Equal(2, result.Eligible);
        Assert.Equal(1, result.Selected);
        Assert.Equal(0, result.Cleared);

        // dry-run 什么都没清，所以"还剩多少"就是全部符合条件的
        Assert.Equal(2, result.Remaining);
    }

    [Fact]
    public async Task SaveAsync_KeepsETagAndLastModified_ForNextConditionalRequest()
    {
        // 这两值以前从来没进过 UrlState：每页都写状态文件，却从没把"能用来问服务端有没有变"的凭据存下来
        var result = BuildResult("https://example.com/etag");
        result.DownloadResult.Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["etag"] = "W/\"abc123\"",
            ["last-modified"] = "Tue, 01 Dec 2026 08:00:00 GMT",
        };

        await this.storage.SaveAsync(result);

        var state = await this.storage.GetUrlStateAsync("https://example.com/etag");
        Assert.NotNull(state);

        // ETag 的 W/ 前缀必须原样保留：改写后服务端不认，条件请求永远命中不了
        Assert.Equal("W/\"abc123\"", state!.ETag);
        Assert.Equal("Tue, 01 Dec 2026 08:00:00 GMT", state.LastModified);
        Assert.False(state.IsTruncated);
    }

    [Fact]
    public async Task SaveAsync_TruncatedPage_IsMarkedSoItIsNeverTreatedAsUnchanged()
    {
        // 截断的页只存了前半段：一旦被 304 认定"没变"，它就永远没有补全的机会
        var result = BuildResult("https://example.com/big");
        result.DownloadResult.IsTruncated = true;

        await this.storage.SaveAsync(result);

        var state = await this.storage.GetUrlStateAsync("https://example.com/big");
        Assert.True(state!.IsTruncated);
        Assert.Equal(string.Empty, state.ETag);
    }

    [Fact]
    public async Task GetTotalCount_ThrowsWhenIndexDirectoryUnreadable()
    {
        // 第 79 项：url_states 不可访问时不能把"读不到"当成"0 条"。
        // 用"同名文件占位"造一个必然失败、且与平台权限无关的读故障：
        // Directory.GetFiles 对"路径是文件"抛 IOException，而修复前 Directory.Exists 会返回 false，
        // 直接跳过并把空索引标记成已构建 —— 面板于是永远显示 0。
        var statesDir = Path.Combine(this.root, "metadata", "url_states");
        Directory.Delete(statesDir, recursive: true);
        await File.WriteAllTextAsync(statesDir, "not a directory");

        await Assert.ThrowsAnyAsync<IOException>(() => this.storage.GetTotalCountAsync());
    }

    [Fact]
    public async Task GetTotalCount_ReturnsZeroWhenIndexDirectoryMissing()
    {
        // 反向：目录真的不存在（首次运行）要当成"没有数据"，不能抛
        var statesDir = Path.Combine(this.root, "metadata", "url_states");
        Directory.Delete(statesDir, recursive: true);
        Directory.Delete(Path.Combine(this.root, "content"), recursive: true);

        Assert.Equal(0, await this.storage.GetTotalCountAsync());
    }

    [Fact]
    public async Task GetRecent_ThrowsWhenAllContentUnreadable()
    {
        // 第 79 项：索引里有、内容一条都读不到时必须抛（上层答 503），
        // 不能返回空列表 —— 那会让 /urls 出现 "total:1、urls:[]" 的自相矛盾。
        // 用"同名目录占位"造读取失败：File.ReadAllTextAsync 对目录路径抛
        // UnauthorizedAccessException/IOException，且与平台权限设置无关。
        await this.storage.SaveAsync(BuildResult("https://example.com/x"));
        var contentFile = GetSingleContentFile();
        File.Delete(contentFile);
        Directory.CreateDirectory(contentFile);

        await Assert.ThrowsAnyAsync<Exception>(() => this.storage.GetRecentAsync(0, 10));
    }

    [Fact]
    public async Task GetRecent_ReturnsRemainingWhenOnlySomeContentUnreadable()
    {
        // 反向：部分读不到不能整页失败（少数坏文件不该让整页不可用），要返回能读的那部分
        await this.storage.SaveAsync(BuildResult("https://example.com/a"));
        await this.storage.SaveAsync(BuildResult("https://example.com/b"));

        var contents = Directory.GetFiles(Path.Combine(this.root, "content"), "*.json", SearchOption.AllDirectories);
        Assert.Equal(2, contents.Length);

        File.Delete(contents[0]);
        Directory.CreateDirectory(contents[0]);

        var recent = await this.storage.GetRecentAsync(0, 10);

        Assert.Single(recent);
    }

    [Fact]
    public async Task SaveThenRead_PreservesFinalUrl()
    {
        // 第 80 项：FinalUrl 只在下载当次的内存结果里有值是不够的 ——
        // 存储用的是精简 DTO（ContentFile/ContentMetadata），不显式映射就会在落盘时丢掉，
        // 面板、导出、回溯解析全都看不到真实落地地址。
        var result = BuildResult("https://example.com/a");
        result.DownloadResult.FinalUrl = "https://example.com/b/";

        await this.storage.SaveAsync(result);

        var recent = await this.storage.GetRecentAsync(0, 10);

        var single = Assert.Single(recent);
        Assert.Equal("https://example.com/a", single.DownloadResult.Url);
        Assert.Equal("https://example.com/b/", single.DownloadResult.FinalUrl);
    }

    [Fact]
    public async Task Read_LegacyContentWithoutFinalUrl_YieldsEmptyString()
    {
        // 旧数据没有 FinalUrl 键：反序列化得到 null，读侧要按空串处理，
        // 不能抛也不能把 null 传给消费方
        await this.storage.SaveAsync(BuildResult("https://example.com/legacy"));

        var contentFile = GetSingleContentFile();
        var json = File.ReadAllText(contentFile);
        var withoutFinalUrl = System.Text.RegularExpressions.Regex.Replace(
            json,
            "\"FinalUrl\"\\s*:\\s*(\"[^\"]*\"|null)\\s*,?",
            string.Empty);
        File.WriteAllText(contentFile, withoutFinalUrl);

        var recent = await this.storage.GetRecentAsync(0, 10);

        var single = Assert.Single(recent);
        Assert.Equal(string.Empty, single.DownloadResult.FinalUrl);
    }

    private string GetSingleContentFile()
    {
        var files = Directory.GetFiles(Path.Combine(this.root, "content"), "*.json", SearchOption.AllDirectories);
        Assert.Single(files);
        return files[0];
    }

    private List<string> FindTempFiles()
    {
        if (!Directory.Exists(this.root))
        {
            return [];
        }

        return Directory.GetFiles(this.root, "*.tmp", SearchOption.AllDirectories).ToList();
    }

    private int CountContentFiles()
    {
        var dir = Path.Combine(this.root, "content");
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").Length : 0;
    }

    private static CrawlResult BuildResult(string url, DateTime? queuedAt = null) => new()
    {
        Request = new CrawlRequest { Url = url, Depth = 0, QueuedAt = queuedAt },
        DownloadResult = new DownloadResult
        {
            Content = "<html><body>ok</body></html>",
            RawData = "<html><body>ok</body></html>"u8.ToArray(),
            ContentType = "text/html",
            StatusCode = 200,
            DownloadTimeMs = 5,
            IsSuccess = true,
        },
        ParseResult = new ParseResult { Title = "t", TextContent = "ok" },
        ProcessedAt = new DateTime(2026, 3, 4, 5, 7, 0, DateTimeKind.Utc),
    };
}