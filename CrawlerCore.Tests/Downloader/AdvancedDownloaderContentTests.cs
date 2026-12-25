using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerEntity.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Downloader;

/// <summary>
/// 下载层内容策略：内存上限、超限截断、二进制落盘、断点续传。
/// 用本地 TcpListener 起一个最小 HTTP 服务，真实走 socket，便于模拟"传到一半断掉"。
/// </summary>
public sealed class AdvancedDownloaderContentTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(Path.GetTempPath(), "crawler-blob-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.blobRoot))
            {
                Directory.Delete(this.blobRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task TextResponse_SmallBody_KeptInMemory()
    {
        var body = Encoding.UTF8.GetBytes("<html><body>" + new string('a', 2000) + "</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();
        downloader.IncludeRawData = true;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Equal(body.Length, result.RawData.Length);
        Assert.Equal(string.Empty, result.ContentFile);
        Assert.Equal(body.Length, result.ContentLength);
        Assert.False(result.IsTruncated);
    }

    [Fact]
    public async Task TextResponse_GzipEncoded_DeclaresSupportAndDecodes()
    {
        var body = Encoding.UTF8.GetBytes("<html><body>" + new string('g', 4000) + "</body></html>");
        await using var server = new MiniHttpServer(body, "text/html") { Gzip = true };
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("ggggg", result.Content);
        Assert.Equal(body.Length, result.ContentLength);
        Assert.Contains("Accept-Encoding: gzip", server.Requests[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TextResponse_BrotliEncoded_DecodedInsteadOfStoredAsGarbage()
    {
        // 回归：真实站点（example.com 经中间层）会无视协商直接回 Content-Encoding: br，
        // 以前只认 gzip/deflate → 压缩流被当正文存成二进制乱码（334 字节 / 312 字符）。
        var body = Encoding.UTF8.GetBytes("<html><body>" + new string('r', 4000) + "</body></html>");
        await using var server = new MiniHttpServer(body, "text/html") { Brotli = true };
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Contains("rrrrr", result.Content);
        Assert.DoesNotContain('\u0013', result.Content);
        Assert.Equal(body.Length, result.ContentLength);
    }

    [Fact]
    public async Task TextResponse_MultipleContentEncodings_UnwrappedInReverseOrder()
    {
        var body = Encoding.UTF8.GetBytes("<html><body>" + new string('m', 4000) + "</body></html>");
        await using var server = new MiniHttpServer(body, "text/html") { GzipOverBrotli = true };
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Contains("mmmmm", result.Content);
        Assert.Equal(body.Length, result.ContentLength);
    }

    [Fact]
    public async Task TextResponse_UnsupportedEncoding_FailsLoudlyInsteadOfStoringGarbage()
    {
        // zstd 这类当前不支持的编码：必须显式失败（错误信息里带编码名），不能静默入库成乱码
        var body = Encoding.UTF8.GetBytes("<html><body>zstd body</body></html>");
        await using var server = new MiniHttpServer(body, "text/html") { ForcedContentEncoding = "zstd" };
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Contains("zstd", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(string.IsNullOrEmpty(result.Content));
    }

    [Fact]
    public async Task TextResponse_OverInlineLimit_SpillsToBlobAndKeepsContent()
    {
        var body = Encoding.UTF8.GetBytes("<html><body>" + new string('b', 5000) + "</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();
        downloader.IncludeRawData = true;
        downloader.MaxInlineBytes = 1024;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Empty(result.RawData);
        Assert.NotEmpty(result.ContentFile);
        Assert.Contains("bbbbb", result.Content);
        Assert.Equal(body.Length, result.ContentLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(), result.ContentSha256);
        Assert.Equal(body.Length, new FileInfo(downloader.BlobStore.GetFullPath(result.ContentFile)).Length);
    }

    [Fact]
    public async Task TextResponse_OverMaxContentBytes_TruncatedAndFlagged()
    {
        var body = Encoding.UTF8.GetBytes(new string('c', 200_000));
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();
        downloader.IncludeRawData = true;
        downloader.MaxContentBytes = 50_000;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.True(result.IsTruncated);
        Assert.Equal(50_000, result.ContentLength);
        Assert.Equal(50_000, result.RawData.Length);

        // 截断页算的是截断后的字节：它是"这条记录"的指纹，不是远端整份资源的指纹
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(body.AsSpan(0, 50_000).ToArray())).ToLowerInvariant(),
            result.ContentSha256);
    }

    [Fact]
    public async Task BinaryResponse_StoredAsFileReferenceOnly()
    {
        var body = new byte[300_000];
        Random.Shared.NextBytes(body);
        await using var server = new MiniHttpServer(body, "application/octet-stream");
        var downloader = this.CreateDownloader();

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Empty(result.RawData);
        Assert.NotEmpty(result.ContentFile);
        Assert.Equal(body.Length, result.ContentLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(), result.ContentSha256);

        var stored = await File.ReadAllBytesAsync(downloader.BlobStore.GetFullPath(result.ContentFile));
        Assert.Equal(body, stored);
    }

    [Fact]
    public async Task InterruptedBinaryDownload_ResumesWithRangeHeader()
    {
        var body = new byte[500_000];
        Random.Shared.NextBytes(body);
        await using var server = new MiniHttpServer(body, "application/octet-stream")
        {
            AbortAfterBodyBytes = 200_000,
        };
        var downloader = this.CreateDownloader();

        // 第一次：服务端发到 200000 字节就断开
        var first = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });
        Assert.False(first.IsSuccess);

        var partialPath = downloader.BlobStore.GetPartialFilePath(server.Url);
        Assert.True(File.Exists(partialPath), "断点分片应被保留，供下次续传");
        Assert.Equal(200_000, new FileInfo(partialPath).Length);

        // 第二次：应带 Range: bytes=200000- 续传
        server.AbortAfterBodyBytes = -1;
        var second = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(second.IsSuccess);
        Assert.Contains(server.Requests, headers => headers.Contains("Range: bytes=200000-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(body.Length, second.ContentLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(), second.ContentSha256);

        var stored = await File.ReadAllBytesAsync(downloader.BlobStore.GetFullPath(second.ContentFile));
        Assert.Equal(body, stored);
        Assert.False(File.Exists(partialPath), "续传完成后分片应转正并清理");
    }

    [Fact]
    public async Task BodyStall_TimesOutAndKeepsPartialInsteadOfHanging()
    {
        var body = new byte[400_000];
        Random.Shared.NextBytes(body);
        await using var server = new MiniHttpServer(body, "application/octet-stream")
        {
            StallAfterBodyBytes = 100_000,
            StallDelay = TimeSpan.FromSeconds(5),
        };
        var downloader = this.CreateDownloader(TimeSpan.FromSeconds(1));

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });
        stopwatch.Stop();

        Assert.False(result.IsSuccess);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"应被空闲超时打断，实际耗时 {stopwatch.Elapsed}");

        var partialPath = downloader.BlobStore.GetPartialFilePath(server.Url);
        Assert.True(File.Exists(partialPath), "超时后已下的部分应保留，供下次续传");
        Assert.InRange(new FileInfo(partialPath).Length, 1, 400_000);
    }

    [Fact]
    public async Task BinaryResponse_DeclaredOverMaxFileBytes_FailsFastWithoutPartial()
    {
        var body = new byte[300_000];
        Random.Shared.NextBytes(body);
        await using var server = new MiniHttpServer(body, "application/octet-stream");
        var downloader = this.CreateDownloader();
        downloader.MaxFileBytes = 100_000;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(413, result.StatusCode);
        Assert.False(File.Exists(downloader.BlobStore.GetPartialFilePath(server.Url)), "确定性失败不该留下分片");
        Assert.Empty(Directory.GetFiles(Path.Combine(this.blobRoot), "*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task BinaryResponse_StreamedOverMaxFileBytes_AbortsAndDropsPartial()
    {
        // 不带 Content-Length：只能边写边数，验证流式路径上的上限也生效
        var body = new byte[300_000];
        Random.Shared.NextBytes(body);
        await using var server = new MiniHttpServer(body, "application/octet-stream")
        {
            OmitContentLength = true,
        };
        var downloader = this.CreateDownloader();
        downloader.MaxFileBytes = 100_000;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(result.IsSuccess);
        Assert.Equal(413, result.StatusCode);
        Assert.False(File.Exists(downloader.BlobStore.GetPartialFilePath(server.Url)), "越界后分片必须丢弃，否则续传永远失败");
    }

    [Fact]
    public async Task TextResponse_OverMaxFileBytes_TruncatesAtFileCap()
    {
        var body = Encoding.UTF8.GetBytes(new string('d', 120_000));
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();
        downloader.MaxContentBytes = 8L * 1024 * 1024;
        downloader.MaxFileBytes = 60_000;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.True(result.IsTruncated);
        Assert.Equal(60_000, result.ContentLength);
    }

    [Fact]
    public async Task TextResponse_RawDataNotConfigured_DefaultsToContentOnly()
    {
        // 默认不保留原始字节：库内默认值和 DownloadsConfig 的默认值必须一致，
        // 否则"没配置"会悄悄变成"保留"，存储随抓取量线性涨上去
        var body = Encoding.UTF8.GetBytes("<html><body>" + new string('d', 3000) + "</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();
        var configuredDefault = new CrawlerFramework.CrawlerEntity.Configuration.DownloadsConfig().IncludeRawData;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.False(configuredDefault);
        Assert.False(downloader.IncludeRawData);
        Assert.True(result.IsSuccess);
        Assert.Empty(result.RawData);
        Assert.Empty(result.ContentFile);
        Assert.Contains("ddddd", result.Content);
        Assert.Equal(body.Length, result.ContentLength);

        // 不存原始字节也要有内容指纹：否则"这条记录有没有变"无从判断
        Assert.Equal(Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(), result.ContentSha256);
    }

    [Fact]
    public async Task TextResponse_RawDataDisabled_KeepsContentOnlyAndSkipsBlob()
    {
        var body = Encoding.UTF8.GetBytes("<html><body>" + new string('e', 5000) + "</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();
        downloader.IncludeRawData = false;
        downloader.MaxInlineBytes = 1024;

        var result = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(result.IsSuccess);
        Assert.Empty(result.RawData);
        Assert.Empty(result.ContentFile);
        Assert.Contains("eeeee", result.Content);
        Assert.Equal(body.Length, result.ContentLength);
        // 连 blobs 目录都不该被建出来：正文已经在 Content 里，没有第二份字节要存
        Assert.Empty(Directory.Exists(this.blobRoot)
            ? Directory.GetFiles(this.blobRoot, "*", SearchOption.AllDirectories)
            : []);
    }

    [Fact]
    public async Task Restart_AfterShutdown_RecreatesClientManagerAndStillDownloads()
    {
        // 监控台是"点停止再点启动"的长驻进程：ShutdownAsync 会 Dispose 客户端管理器，
        // 不重建的话第二轮每个请求都是 ObjectDisposedException（实测 0 页，日志全是这个异常）
        var body = Encoding.UTF8.GetBytes("<html><body>restart ok</body></html>");
        await using var server = new MiniHttpServer(body, "text/html");
        var downloader = this.CreateDownloader();

        var first = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });
        Assert.True(first.IsSuccess);

        await downloader.ShutdownAsync();
        await downloader.InitializeAsync();

        var second = await downloader.DownloadAsync(new CrawlRequest { Url = server.Url });

        Assert.True(second.IsSuccess);
        Assert.Contains("restart ok", second.Content);
        Assert.Equal(2, server.Requests.Count);
    }

    private AdvancedDownloader CreateDownloader(TimeSpan? timeout = null)
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 2,
        };

        var downloader = new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 2),
            new RotatingUserAgentService(null),
            new ProxyManager(null),
            blobStore: new ContentBlobStore(this.blobRoot),
            httpClientManagerFactory: () => new SimpleHttpClientManager(maxClients: 2));

        config.RetryPolicy.MaxRetries = 0;
        downloader.Timeout = timeout ?? TimeSpan.FromSeconds(10);
        return downloader;
    }
}

/// <summary>
/// 最小 HTTP/1.1 服务：固定正文、支持 Range/ETag、可指定"发多少字节后强行断开"。
/// </summary>
internal sealed class MiniHttpServer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cts = new();
    private readonly Task acceptLoop;
    private readonly byte[] body;
    private readonly string contentType;
    private readonly List<string> requests = new();
    private readonly object requestLock = new();
    private int abortUsed;
    private int stallUsed;

    public MiniHttpServer(byte[] body, string contentType)
    {
        this.body = body;
        this.contentType = contentType;
        this.listener = new TcpListener(IPAddress.Loopback, 0);
        this.listener.Start();
        this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
        this.acceptLoop = Task.Run(this.AcceptLoopAsync);
    }

    public int Port { get; }

    public string Url => $"http://127.0.0.1:{this.Port}/file";

    public string ETag { get; set; } = "\"v1\"";

    /// <summary>
    /// Gets or sets 只发这么多个正文字节就断开（模拟网络中断）；-1 表示正常发完。
    /// </summary>
    public int AbortAfterBodyBytes { get; set; } = -1;

    /// <summary>
    /// Gets or sets 发到这么多字节后卡住一段时间（模拟服务端假死），-1 表示不卡。
    /// </summary>
    public int StallAfterBodyBytes { get; set; } = -1;

    /// <summary>
    /// Gets or sets 卡住的时长。
    /// </summary>
    public TimeSpan StallDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets or sets a value indicating whether 响应头不带 Content-Length（靠连接关闭定界）.
    /// </summary>
    public bool OmitContentLength { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 响应体用 gzip 压缩并带 Content-Encoding: gzip.
    /// </summary>
    public bool Gzip { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 响应体用 brotli 压缩并带 Content-Encoding: br.
    /// </summary>
    public bool Brotli { get; set; }

    /// <summary>
    /// Gets or sets 先 brotli 再 gzip（对应 Content-Encoding: gzip, br 的多段编码）.
    /// </summary>
    public bool GzipOverBrotli { get; set; }

    /// <summary>
    /// Gets or sets 强行声明一个下载器不负责解的编码，正文原样发出——用来盯住"解不了就报错，而不是把压缩流当正文存".
    /// </summary>
    public string? ForcedContentEncoding { get; set; }

    /// <summary>
    /// Gets or sets 200 响应里带的 Last-Modified（它落在 Content.Headers 上，不在 response.Headers）.
    /// </summary>
    public string? LastModified { get; set; } = "Tue, 01 Dec 2026 08:00:00 GMT";

    /// <summary>
    /// Gets or sets a value indicating whether 一律回 304（带 ETag、无正文）——模拟"服务端确认内容没变".
    /// </summary>
    public bool NotModified { get; set; }

    /// <summary>
    /// Gets or sets 非空时对所有请求答 302，Location 用这个值.
    /// </summary>
    /// <remarks>
    /// 用两个服务器拼一条重定向链：A 只答 302 指向 B，B 答 200。
    /// 这样 <see cref="CrawlRequest"/> 的原始地址与真实落地地址必然不同，
    /// 才能验证 <c>DownloadResult.FinalUrl</c> 拿到的是后者。
    /// </remarks>
    public string? RedirectLocation { get; set; }

    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (this.requestLock)
            {
                return this.requests.ToArray();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await this.cts.CancelAsync();
        this.listener.Stop();
        try
        {
            await this.acceptLoop;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        this.cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!this.cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await this.listener.AcceptTcpClientAsync(this.cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => this.HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var header = await ReadHeadersAsync(stream);
                if (string.IsNullOrEmpty(header))
                {
                    return;
                }

                lock (this.requestLock)
                {
                    this.requests.Add(header);
                }

                if (this.RedirectLocation is { Length: > 0 } redirectTarget)
                {
                    // 只答 302：链的第二跳由另一个服务器（或同一个）提供 200
                    var redirectHeader = new StringBuilder();
                    redirectHeader.Append("HTTP/1.1 302 Found\r\n");
                    redirectHeader.Append($"Location: {redirectTarget}\r\n");
                    redirectHeader.Append("Content-Length: 0\r\n");
                    redirectHeader.Append("Connection: close\r\n\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(redirectHeader.ToString()));
                    await stream.FlushAsync();
                    return;
                }

                if (this.NotModified)
                {
                    var notModifiedHeader = new StringBuilder();
                    notModifiedHeader.Append("HTTP/1.1 304 Not Modified\r\n");
                    notModifiedHeader.Append($"ETag: {this.ETag}\r\n");
                    notModifiedHeader.Append("Connection: close\r\n\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(notModifiedHeader.ToString()));
                    await stream.FlushAsync();
                    return;
                }

                if (this.Gzip)
                {
                    await WriteEncodedAsync(stream, Compress(this.body, "gzip"), "gzip", this.contentType);
                    return;
                }

                if (this.Brotli)
                {
                    await WriteEncodedAsync(stream, Compress(this.body, "br"), "br", this.contentType);
                    return;
                }

                if (this.GzipOverBrotli)
                {
                    // 服务端语义：先 gzip 压一次，再 br 压一次 → 声明顺序 "gzip, br"，解码必须从后往前
                    var payload = Compress(Compress(this.body, "gzip"), "br");
                    await WriteEncodedAsync(stream, payload, "gzip, br", this.contentType);
                    return;
                }

                if (this.ForcedContentEncoding != null)
                {
                    await WriteEncodedAsync(stream, this.body, this.ForcedContentEncoding, this.contentType);
                    return;
                }

                var start = 0;
                var rangeLine = header
                    .Split("\r\n")
                    .FirstOrDefault(line => line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                if (rangeLine != null)
                {
                    var spec = rangeLine["Range:".Length..].Trim();
                    var dash = spec.IndexOf('-');
                    if (spec.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && dash > "bytes=".Length)
                    {
                        start = int.Parse(spec["bytes=".Length..dash]);
                    }
                }

                start = Math.Clamp(start, 0, this.body.Length);
                var isPartial = start > 0;
                var slice = this.body.AsMemory(start);

                var headerBuilder = new StringBuilder();
                headerBuilder.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                headerBuilder.Append($"Content-Type: {this.contentType}\r\n");
                headerBuilder.Append($"ETag: {this.ETag}\r\n");
                if (this.LastModified != null)
                {
                    headerBuilder.Append($"Last-Modified: {this.LastModified}\r\n");
                }
                headerBuilder.Append("Accept-Ranges: bytes\r\n");
                if (isPartial)
                {
                    headerBuilder.Append($"Content-Range: bytes {start}-{this.body.Length - 1}/{this.body.Length}\r\n");
                }

                // 不报长度：模拟 chunked/闭合定界的响应，客户端只能边收边数
                if (!this.OmitContentLength)
                {
                    headerBuilder.Append($"Content-Length: {slice.Length}\r\n");
                }

                headerBuilder.Append("Connection: close\r\n\r\n");

                var headerBytes = Encoding.ASCII.GetBytes(headerBuilder.ToString());
                await stream.WriteAsync(headerBytes);

                var abortAt = Interlocked.CompareExchange(ref this.abortUsed, 1, 0) == 0 ? this.AbortAfterBodyBytes : -1;
                if (abortAt >= 0 && abortAt < slice.Length)
                {
                    await stream.WriteAsync(slice[..abortAt]);
                    await stream.FlushAsync();
                    client.Client.Close();
                    return;
                }

                var stallAt = Interlocked.CompareExchange(ref this.stallUsed, 1, 0) == 0 ? this.StallAfterBodyBytes : -1;
                if (stallAt >= 0 && stallAt < slice.Length)
                {
                    await stream.WriteAsync(slice[..stallAt]);
                    await stream.FlushAsync();
                    await Task.Delay(this.StallDelay);
                    await stream.WriteAsync(slice[stallAt..]);
                    await stream.FlushAsync();
                    return;
                }

                await stream.WriteAsync(slice);
                await stream.FlushAsync();
            }
            catch (IOException)
            {
                // 客户端主动断开，忽略
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static byte[] Compress(byte[] body, string encoding)
    {
        using var buffer = new MemoryStream();
        using (Stream compressor = encoding switch
        {
            "gzip" => new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true),
            "br" => new System.IO.Compression.BrotliStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true),
            "deflate" => new System.IO.Compression.DeflateStream(buffer, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true),
            _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
        })
        {
            compressor.Write(body);
        }

        return buffer.ToArray();
    }

    private static async Task WriteEncodedAsync(NetworkStream stream, byte[] payload, string contentEncoding, string contentType)
    {
        var header = new StringBuilder();
        header.Append("HTTP/1.1 200 OK\r\n");
        header.Append($"Content-Type: {contentType}\r\n");
        header.Append($"Content-Encoding: {contentEncoding}\r\n");
        header.Append($"Content-Length: {payload.Length}\r\n");
        header.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()));
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream)
    {
        var buffer = new byte[4096];
        var collected = new StringBuilder();
        while (collected.Length < 32_768)
        {
            var read = await stream.ReadAsync(buffer);
            if (read <= 0)
            {
                break;
            }

            collected.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (collected.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        return collected.ToString();
    }
}