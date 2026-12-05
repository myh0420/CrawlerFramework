// CrawlerEntity/Storage/ContentBlobStore.cs
namespace CrawlerFramework.CrawlerEntity.Storage;

using System.Security.Cryptography;
using System.Text.Json;
using CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 一个已落盘内容块的描述。
/// </summary>
/// <param name="RelativePath">相对 blobs 根目录的路径（入库时保存这个值，便于迁移）。</param>
/// <param name="Sha256">内容 SHA-256（小写十六进制），同名即同内容，天然去重。</param>
/// <param name="Length">字节数。</param>
public sealed record BlobInfo(string RelativePath, string Sha256, long Length);

/// <summary>
/// 断点续传凭据：已有 .part 文件、已下载字节数和用于 If-Range 的校验值。
/// </summary>
/// <param name="Offset">已落盘字节数，即下一次 Range 的起点。</param>
/// <param name="ETag">服务端 ETag，用作 If-Range。</param>
/// <param name="LastModified">服务端 Last-Modified，ETag 缺失时退化为它。</param>
public sealed record ResumeTicket(long Offset, string? ETag, string? LastModified);

/// <summary>
/// 正文内容块存储：大文件与二进制内容落盘，数据库只保存相对路径。
/// </summary>
/// <remarks>
/// <para>布局：<c>{root}/{hash前两位}/{sha256}{扩展名}</c>，按内容哈希寻址，重复内容只写一次。</para>
/// <para>续传：<c>{root}/.partial/{url哈希}.part</c> 与同名 <c>.meta</c>（记录 ETag/Last-Modified/总长度）。</para>
/// <para>只依赖 BCL，下载器与各存储实现共用同一套规则。</para>
/// </remarks>
public sealed class ContentBlobStore
{
    /// <summary>
    /// 临时分片目录名。
    /// </summary>
    public const string PartialDirectoryName = ".partial";

    private const string MetaExtension = ".meta";

    private static readonly Dictionary<string, string> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text/html"] = ".html",
        ["application/xhtml+xml"] = ".xhtml",
        ["text/plain"] = ".txt",
        ["text/css"] = ".css",
        ["text/csv"] = ".csv",
        ["application/json"] = ".json",
        ["application/ld+json"] = ".json",
        ["application/xml"] = ".xml",
        ["text/xml"] = ".xml",
        ["application/javascript"] = ".js",
        ["text/javascript"] = ".js",
        ["application/pdf"] = ".pdf",
        ["application/zip"] = ".zip",
        ["application/gzip"] = ".gz",
        ["application/msword"] = ".doc",
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = ".docx",
        ["application/vnd.ms-excel"] = ".xls",
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = ".xlsx",
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
        ["image/svg+xml"] = ".svg",
        ["image/bmp"] = ".bmp",
        ["image/avif"] = ".avif",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["audio/mpeg"] = ".mp3",
        ["audio/ogg"] = ".ogg",
        ["audio/wav"] = ".wav",
        ["font/woff"] = ".woff",
        ["font/woff2"] = ".woff2",
    };

    private static readonly string[] TextualFragments =
    [
        "text/",
        "html",
        "xml",
        "json",
        "javascript",
        "x-www-form-urlencoded",
        "csv",
        "yaml",
    ];

    private readonly object gate = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ContentBlobStore"/> class.
    /// </summary>
    /// <param name="rootDirectory">blobs 根目录，为空时取 <see cref="DefaultRootDirectory"/>。</param>
    public ContentBlobStore(string? rootDirectory = null)
    {
        this.RootDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRootDirectory : rootDirectory);
    }

    /// <summary>
    /// Gets 默认根目录：数据目录下的 blobs。
    /// </summary>
    public static string DefaultRootDirectory => Path.Combine(CrawlerDefaults.DataDirectory, "blobs");

    /// <summary>
    /// Gets blobs 根目录（绝对路径）。
    /// </summary>
    public string RootDirectory { get; }

    /// <summary>
    /// 判断某个媒体类型是否属于"文本类"，文本类才需要读进内存交给解析器。
    /// </summary>
    /// <param name="mediaType">形如 text/html 的媒体类型。</param>
    /// <returns>文本类返回 true；空值按文本类处理，保持旧行为。</returns>
    public static bool IsTextual(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return true;
        }

        return TextualFragments.Any(fragment => mediaType.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 依据媒体类型推断扩展名。
    /// </summary>
    /// <param name="mediaType">媒体类型。</param>
    /// <returns>扩展名，未知类型返回 .bin。</returns>
    public static string ExtensionFor(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return ".bin";
        }

        var normalized = mediaType.Split(';')[0].Trim();
        if (ExtensionMap.TryGetValue(normalized, out var ext))
        {
            return ext;
        }

        // 形如 image/*、video/* 的未知子类型，退回大类后缀，避免一律 .bin
        var slash = normalized.IndexOf('/');
        if (slash > 0)
        {
            var major = normalized[..slash].ToLowerInvariant();
            if (major is "image" or "video" or "audio" or "font")
            {
                return "." + major;
            }
        }

        return ".bin";
    }

    /// <summary>
    /// 把内存中的字节写成一个内容块。
    /// </summary>
    /// <param name="data">内容字节。</param>
    /// <param name="mediaType">媒体类型，用于选扩展名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>内容块描述。</returns>
    public async Task<BlobInfo> WriteAsync(byte[] data, string? mediaType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);

        var hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var relativePath = this.BuildRelativePath(hash, mediaType);
        var fullPath = this.GetFullPath(relativePath);

        if (File.Exists(fullPath))
        {
            return new BlobInfo(relativePath, hash, data.Length);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        await File.WriteAllBytesAsync(tempPath, data, cancellationToken);
        MoveIntoPlace(tempPath, fullPath);

        return new BlobInfo(relativePath, hash, data.Length);
    }

    /// <summary>
    /// 把流写入内容块，边写边算哈希，内存占用与文件大小无关。
    /// </summary>
    /// <param name="source">源流。</param>
    /// <param name="mediaType">媒体类型。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>内容块描述。</returns>
    public async Task<BlobInfo> WriteStreamAsync(Stream source, string? mediaType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var scratchDir = Path.Combine(this.RootDirectory, PartialDirectoryName);
        Directory.CreateDirectory(scratchDir);
        var scratchPath = Path.Combine(scratchDir, Guid.NewGuid().ToString("N") + ".scratch");

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;

        try
        {
            await using (var file = new FileStream(scratchPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    hasher.AppendData(buffer, 0, read);
                    total += read;
                }
            }

            var hash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            var relativePath = this.BuildRelativePath(hash, mediaType);
            var fullPath = this.GetFullPath(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            MoveIntoPlace(scratchPath, fullPath);

            return new BlobInfo(relativePath, hash, total);
        }
        finally
        {
            TryDelete(scratchPath);
        }
    }

    /// <summary>
    /// 清理过期的断点分片（进程被强杀、服务端永久 404 等情况下分片不会有人来续，需要回收）.
    /// </summary>
    /// <param name="maxAge">超过这个年龄的分片会被删除。</param>
    /// <returns>删除的分片对数（.part 计数，同名的 .meta 一并清掉）。</returns>
    public int CleanupStalePartials(TimeSpan maxAge)
    {
        var dir = Path.Combine(this.RootDirectory, PartialDirectoryName);
        if (!Directory.Exists(dir))
        {
            return 0;
        }

        var cutoff = DateTime.UtcNow - maxAge;
        var removed = 0;

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            DateTime lastWrite;
            try
            {
                lastWrite = File.GetLastWriteTimeUtc(file);
            }
            catch (IOException)
            {
                continue;
            }

            if (lastWrite >= cutoff)
            {
                continue;
            }

            if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            {
                removed++;
                TryDelete(Path.ChangeExtension(file, MetaExtension));
            }

            TryDelete(file);
        }

        return removed;
    }

    /// <summary>
    /// 枚举落盘的内容块（不含 .partial 断点分片，那部分归 <see cref="CleanupStalePartials"/> 管）.
    /// </summary>
    /// <returns>内容块清单，RelativePath 使用 / 分隔。</returns>
    public IReadOnlyList<BlobInfo> EnumerateBlobs()
    {
        var root = Path.GetFullPath(this.RootDirectory + Path.DirectorySeparatorChar);
        if (!Directory.Exists(root))
        {
            return Array.Empty<BlobInfo>();
        }

        var partialPrefix = PartialDirectoryName + Path.DirectorySeparatorChar;
        var blobs = new List<BlobInfo>();

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(file);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = full.Substring(root.Length).Replace('\\', '/');
            if (relative.StartsWith(partialPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long length;
            try
            {
                length = new FileInfo(full).Length;
            }
            catch (IOException)
            {
                continue;
            }

            // 目录结构与文件名都是按 sha256 生成的：blobs/<hash 前 2 位>/<hash><ext>
            blobs.Add(new BlobInfo(relative, Path.GetFileNameWithoutExtension(full), length));
        }

        return blobs;
    }

    /// <summary>
    /// 取出某个 URL 的续传凭据。
    /// </summary>
    /// <param name="url">请求 URL。</param>
    /// <returns>存在未完成分片且有字节时返回凭据，否则返回 null。</returns>
    public ResumeTicket? TryGetResumeTicket(string url)
    {
        var (partPath, metaPath) = this.GetPartialPaths(url);
        if (!File.Exists(partPath))
        {
            return null;
        }

        var length = new FileInfo(partPath).Length;
        if (length <= 0)
        {
            return null;
        }

        PartialMeta? meta = null;
        try
        {
            if (File.Exists(metaPath))
            {
                meta = JsonSerializer.Deserialize<PartialMeta>(File.ReadAllText(metaPath));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // meta 坏了就当没有：仍可从 offset 续传，只是放弃 If-Range 强校验
            meta = null;
        }

        return new ResumeTicket(length, meta?.ETag, meta?.LastModified);
    }

    /// <summary>
    /// 记录 / 更新分片的校验信息。
    /// </summary>
    /// <param name="url">请求 URL。</param>
    /// <param name="etag">ETag。</param>
    /// <param name="lastModified">Last-Modified。</param>
    /// <param name="totalLength">服务端声明的总长度。</param>
    public void SaveResumeMetadata(string url, string? etag, string? lastModified, long? totalLength)
    {
        var (partPath, metaPath) = this.GetPartialPaths(url);
        if (!File.Exists(partPath))
        {
            return;
        }

        try
        {
            var meta = new PartialMeta(etag, lastModified, totalLength);
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta));
        }
        catch (IOException)
        {
            // 元数据只是加速/强校验用，写不进去不影响续传本身
        }
    }

    /// <summary>
    /// 取（或创建）某个 URL 的分片文件全路径。
    /// </summary>
    /// <param name="url">请求 URL。</param>
    /// <returns>分片文件绝对路径。</returns>
    public string GetPartialFilePath(string url)
    {
        var (partPath, _) = this.GetPartialPaths(url);
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        return partPath;
    }

    /// <summary>
    /// 把分片转正为内容块：流式算哈希、移动到最终位置、清理元数据。
    /// </summary>
    /// <param name="url">请求 URL。</param>
    /// <param name="mediaType">媒体类型。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>内容块描述。</returns>
    public async Task<BlobInfo> CommitPartialAsync(string url, string? mediaType, CancellationToken cancellationToken = default)
    {
        var (partPath, metaPath) = this.GetPartialPaths(url);
        if (!File.Exists(partPath))
        {
            throw new FileNotFoundException("分片文件不存在，无法提交", partPath);
        }

        string hash;
        using (var stream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
            }

            hash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        var length = new FileInfo(partPath).Length;
        var relativePath = this.BuildRelativePath(hash, mediaType);
        var fullPath = this.GetFullPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        MoveIntoPlace(partPath, fullPath, overwrite: true);
        TryDelete(metaPath);

        return new BlobInfo(relativePath, hash, length);
    }

    /// <summary>
    /// 丢弃某个 URL 的分片与元数据。
    /// </summary>
    /// <param name="url">请求 URL。</param>
    public void DiscardPartial(string url)
    {
        var (partPath, metaPath) = this.GetPartialPaths(url);
        TryDelete(partPath);
        TryDelete(metaPath);
    }

    /// <summary>
    /// 相对路径转绝对路径，并阻止越界访问。
    /// </summary>
    /// <param name="relativePath">相对 blobs 根目录的路径。</param>
    /// <returns>绝对路径。</returns>
    /// <exception cref="ArgumentException">路径越出根目录。</exception>
    public string GetFullPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("内容块路径不能为空", nameof(relativePath));
        }

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var full = Path.GetFullPath(Path.Combine(this.RootDirectory, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = this.RootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? this.RootDirectory
            : this.RootDirectory + Path.DirectorySeparatorChar;

        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"内容块路径越出根目录：{relativePath}", nameof(relativePath));
        }

        return full;
    }

    /// <summary>
    /// 内容块是否存在。
    /// </summary>
    /// <param name="relativePath">相对路径。</param>
    /// <returns>存在返回 true。</returns>
    public bool Exists(string relativePath) => File.Exists(this.GetFullPath(relativePath));

    /// <summary>
    /// 读取内容块全部字节（供读取侧按需回填）。
    /// </summary>
    /// <param name="relativePath">相对路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>内容字节。</returns>
    public Task<byte[]> ReadAllBytesAsync(string relativePath, CancellationToken cancellationToken = default)
        => File.ReadAllBytesAsync(this.GetFullPath(relativePath), cancellationToken);

    private string BuildRelativePath(string hash, string? mediaType)
        => hash[..2] + "/" + hash + ExtensionFor(mediaType);

    private (string PartPath, string MetaPath) GetPartialPaths(string url)
    {
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var dir = Path.Combine(this.RootDirectory, PartialDirectoryName);
        return (Path.Combine(dir, key + ".part"), Path.Combine(dir, key + MetaExtension));
    }

    private static void MoveIntoPlace(string source, string destination, bool overwrite = false)
    {
        lock (string.Intern(destination))
        {
            if (File.Exists(destination))
            {
                if (!overwrite)
                {
                    TryDelete(source);
                    return;
                }

                File.Delete(destination);
            }

            File.Move(source, destination);
        }
    }

    private static void TryDelete(string path)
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
            // 清理失败不阻断下载，残留由 .partial 目录自然清理
        }
    }

    private sealed record PartialMeta(string? ETag, string? LastModified, long? TotalLength);
}