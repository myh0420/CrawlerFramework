// CrawlerDownloader/Services/ProxySupplierClient.cs

namespace CrawlerFramework.CrawlerDownloader.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>
/// 从外部供应商拉取代理列表（只负责"取回来 + 解析成地址"，不碰池子）.
/// </summary>
/// <remarks>
/// <para>
/// 三条硬规则，都是为了不把代理这件事做成新的故障源：
/// </para>
/// <list type="number">
/// <item><description>
/// **必须直连**：拉列表的请求本身绝不能走代理池。池子空了/全挂了要能拉，走代理会自举失败。
/// </description></item>
/// <item><description>
/// **只认 http/https**：这是个外部 URL 注入点，别的协议一律拒绝。
/// </description></item>
/// <item><description>
/// **解析失败就是失败**：不猜、不兜底，宁可这轮不更新，也不能把一堆垃圾地址塞进池子。
/// </description></item>
/// </list>
/// <para>
/// 响应体格式没有统一标准，这里覆盖两种最常见的：JSON（数组或带 <c>data</c>/<c>proxies</c>/<c>list</c> 数组的对象）
/// 与纯文本（一行一个）。文本行按"第一个空白或逗号前的内容"当地址，注释行 <c>#</c> 跳过。
/// </para>
/// </remarks>
public sealed class ProxySupplierClient
{
    /// <summary>
    /// 响应体最多读这么多字符（再多就是给了个网页，不是列表）.
    /// </summary>
    public const int MaxBodyChars = 262144;

    /// <summary>
    /// 单次最多接收多少个地址.
    /// </summary>
    public const int MaxEntries = 500;

    /// <summary>
    /// 最多跟随几跳重定向（每一跳都重新校验协议与主机白名单）.
    /// </summary>
    public const int MaxRedirects = 3;

    private readonly ILogger? logger;

    private readonly HttpMessageHandler? handler;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProxySupplierClient"/> class.
    /// </summary>
    /// <param name="logger">日志（可空）.</param>
    /// <param name="handler">自定义 handler（测试用；为空时内部建一个强制直连的）.</param>
    public ProxySupplierClient(ILogger? logger = null, HttpMessageHandler? handler = null)
    {
        this.logger = logger;
        this.handler = handler;
    }

    /// <summary>
    /// 拉取并解析供应商列表.
    /// </summary>
    /// <param name="url">供应商地址（http/https）.</param>
    /// <param name="apiKey">API Key（空表示不带鉴权头）.</param>
    /// <param name="timeoutSeconds">超时（秒，clamp 到 1~120）.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <param name="allowedHosts">允许访问的主机白名单（空/缺省 = 只校验协议）.</param>
    /// <returns>拉取结果；失败时 <see cref="ProxySupplierFetchResult.Entries"/> 为空.</returns>
    public async Task<ProxySupplierFetchResult> FetchAsync(
        string url,
        string? apiKey,
        int timeoutSeconds = 15,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? allowedHosts = null)
    {
        var fetchedAt = DateTime.UtcNow;

        if (!TryValidateUrl(url, allowedHosts, out var error))
        {
            return new ProxySupplierFetchResult
            {
                Success = false,
                Error = error,
                FetchedAtUtc = fetchedAt,
            };
        }

        var timeout = Math.Clamp(timeoutSeconds, 1, 120);
        try
        {
            using var client = new HttpClient(this.handler ?? CreateDirectHandler(), disposeHandler: this.handler == null)
            {
                Timeout = TimeSpan.FromSeconds(timeout),
            };
            client.DefaultRequestHeaders.Add("User-Agent", UserAgent);

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                // 两种最常见的鉴权头一起发：不同供应商各认一种，多带一个无害
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                client.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", apiKey);
            }

            // 重定向自己跟：HttpClientHandler 自动跟随不会重新校验目标，一个 302 就能把
            // "只允许 http/https + 白名单" 全部绕开（经典的 SSRF 绕过点）
            var target = new Uri(url, UriKind.Absolute);
            HttpResponseMessage? response = null;
            var redirects = 0;
            try
            {
                for (; ; )
                {
                    response?.Dispose();
                    response = await client
                        .GetAsync(target, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);

                    if (!IsRedirect(response.StatusCode))
                    {
                        break;
                    }

                    if (redirects >= MaxRedirects)
                    {
                        return new ProxySupplierFetchResult
                        {
                            Success = false,
                            Error = $"重定向次数超过 {MaxRedirects} 次",
                            Redirects = redirects,
                            FetchedAtUtc = fetchedAt,
                        };
                    }

                    var location = response.Headers.Location;
                    if (location == null)
                    {
                        return new ProxySupplierFetchResult
                        {
                            Success = false,
                            Error = $"HTTP {(int)response.StatusCode}（缺少 Location）",
                            Redirects = redirects,
                            FetchedAtUtc = fetchedAt,
                        };
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(target, location);
                    if (!TryValidateUrl(next.ToString(), allowedHosts, out var redirectError))
                    {
                        // 不跟随、也不把被拒地址原样回显：它可能带 token
                        return new ProxySupplierFetchResult
                        {
                            Success = false,
                            Error = $"重定向被拒绝：{redirectError}",
                            Redirects = redirects,
                            FetchedAtUtc = fetchedAt,
                        };
                    }

                    this.logger?.LogDebug(
                        "代理供应商重定向：{FromHost} → {ToHost}（第 {Hop} 跳）",
                        target.Host,
                        next.Host,
                        redirects + 1);

                    redirects++;
                    target = next;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new ProxySupplierFetchResult
                    {
                        Success = false,
                        Error = $"HTTP {(int)response.StatusCode}",
                        Redirects = redirects,
                        FetchedAtUtc = fetchedAt,
                    };
                }

                var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
                var parsed = ParseEntries(body);

                this.logger?.LogInformation(
                    "代理供应商列表已拉取：{Accepted} 个可用，{Rejected} 个被拒（响应 {Chars} 字符，{Redirects} 次重定向）",
                    parsed.Entries.Count,
                    parsed.Rejected,
                    body.Length,
                    redirects);

                return new ProxySupplierFetchResult
                {
                    Success = true,
                    Entries = parsed.Entries,
                    Rejected = parsed.Rejected,
                    BodyChars = body.Length,
                    Redirects = redirects,
                    FetchedAtUtc = fetchedAt,
                };
            }
            finally
            {
                response?.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ProxySupplierFetchResult
            {
                Success = false,
                Error = $"拉取超时（{timeout}s）",
                FetchedAtUtc = fetchedAt,
            };
        }
        catch (Exception ex)
        {
            return new ProxySupplierFetchResult
            {
                Success = false,
                Error = ex.Message,
                FetchedAtUtc = fetchedAt,
            };
        }
    }

    /// <summary>
    /// 判断主机是否落在白名单内（空名单 = 放行）.
    /// </summary>
    /// <param name="host">待判断主机.</param>
    /// <param name="allowedHosts">白名单.</param>
    /// <returns>是否允许.</returns>
    /// <remarks>规则与配置校验共用 <see cref="CrawlerEntity.Configuration.SupplierHostAllowList"/>，避免"校验一套、运行一套"。</remarks>
    public static bool IsHostAllowed(string? host, IReadOnlyCollection<string>? allowedHosts)
        => CrawlerEntity.Configuration.SupplierHostAllowList.IsAllowed(host, allowedHosts);

    /// <summary>
    /// 校验并规范化一条白名单项（去空白、小写、去掉结尾点）.
    /// </summary>
    /// <param name="entry">原始条目.</param>
    /// <param name="normalized">规范化结果.</param>
    /// <returns>是否合法.</returns>
    public static bool TryNormalizeAllowedHost(string? entry, out string normalized)
        => CrawlerEntity.Configuration.SupplierHostAllowList.TryNormalize(entry, out normalized);

    private static bool IsRedirect(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.Moved
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
    }

    /// <summary>
    /// 把响应体解析成代理地址（已归一化、去重）.
    /// </summary>
    /// <remarks>
    /// 单独暴露成静态方法：格式判断是最容易出错的一环，必须能脱离网络单独测。
    /// </remarks>
    /// <param name="body">响应体.</param>
    /// <returns>解析结果.</returns>
    public static ProxySupplierParseResult ParseEntries(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new ProxySupplierParseResult();
        }

        var candidates = TryReadJson(body, out var jsonCandidates)
            ? jsonCandidates
            : ReadLines(body);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<string>();
        var rejected = 0;
        foreach (var candidate in candidates)
        {
            if (entries.Count >= MaxEntries)
            {
                break;
            }

            var address = ProxyManager.NormalizeProxyAddress(CleanCandidate(candidate));
            if (string.IsNullOrEmpty(address))
            {
                rejected++;
                continue;
            }

            if (seen.Add(address))
            {
                entries.Add(address);
            }
        }

        return new ProxySupplierParseResult { Entries = entries, Rejected = rejected };
    }

    private static bool TryValidateUrl(string url, IReadOnlyCollection<string>? allowedHosts, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "未配置供应商地址";
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            error = "供应商地址不是绝对 URL";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = $"供应商地址只允许 http/https（当前 {uri.Scheme}）";
            return false;
        }

        if (!IsHostAllowed(uri.Host, allowedHosts))
        {
            // 只报主机名，不回显完整 URL：可能带 token
            error = $"供应商主机 {uri.Host} 不在白名单内（crawlerConfig:Proxy:supplierAllowedHosts）";
            return false;
        }

        return true;
    }

    private static HttpClientHandler CreateDirectHandler()
    {
        // 显式关掉系统代理：拉列表这一步必须直连，否则代理池全挂时连"拉新代理"都做不到。
        // 自动重定向必须关掉：handler 层的跟随不会重新校验目标，一个 302 就能绕过协议与白名单检查，
        // 故改为在 FetchAsync 里手动跟、每跳重新校验（最多 MaxRedirects 跳）。
        return new HttpClientHandler
        {
            UseProxy = false,
            Proxy = null,
            UseCookies = false,
            AllowAutoRedirect = false,
        };
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var buffer = new char[8192];
        var builder = new StringBuilder();
        while (builder.Length < MaxBodyChars)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            var take = Math.Min(read, MaxBodyChars - builder.Length);
            builder.Append(buffer, 0, take);
        }

        return builder.ToString();
    }

    private static bool TryReadJson(string body, out List<string> candidates)
    {
        candidates = [];
        var trimmed = body.TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '[' && trimmed[0] != '{'))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            CollectJson(document.RootElement, candidates, depth: 0);
            return candidates.Count > 0;
        }
        catch (JsonException)
        {
            // 长得像 JSON 但不是：交给按行解析，别整轮判失败
            candidates.Clear();
            return false;
        }
    }

    private static void CollectJson(JsonElement element, List<string> candidates, int depth)
    {
        if (depth > 3)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectJson(item, candidates, depth + 1);
                }

                break;

            case JsonValueKind.String:
                var text = element.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    candidates.Add(text);
                }

                break;

            case JsonValueKind.Object:
                // 常见字段直接取；认不出就继续往子对象/子数组里找
                foreach (var name in new[] { "proxy", "address", "server", "url", "host", "ip" })
                {
                    if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        var fieldValue = value.GetString();
                        if (string.IsNullOrWhiteSpace(fieldValue))
                        {
                            return;
                        }

                        // host/ip 是分开给的，要拼上 port；其余字段通常已经带了端口
                        if ((name == "host" || name == "ip") &&
                            element.TryGetProperty("port", out var port) &&
                            port.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        {
                            candidates.Add(fieldValue + ":" + port.ToString());
                        }
                        else
                        {
                            candidates.Add(fieldValue);
                        }

                        return;
                    }
                }

                foreach (var name in new[] { "proxies", "data", "list", "items", "result" })
                {
                    if (element.TryGetProperty(name, out var nested) &&
                        (nested.ValueKind == JsonValueKind.Array || nested.ValueKind == JsonValueKind.Object))
                    {
                        CollectJson(nested, candidates, depth + 1);
                        return;
                    }
                }

                break;
        }
    }

    private static List<string> ReadLines(string body)
    {
        var lines = new List<string>();
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            lines.Add(line);
        }

        return lines;
    }

    private static string CleanCandidate(string candidate)
    {
        // 兼容 "host:port # 备注" 与 "host:port,host2:port2" 这类写法
        var text = candidate.Trim();
        var cut = text.IndexOfAny([' ', '\t', ',', ';', '|', '#']);
        return cut < 0 ? text : text[..cut].Trim();
    }

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
}

/// <summary>
/// 一次供应商拉取的结果.
/// </summary>
public sealed class ProxySupplierFetchResult
{
    /// <summary>
    /// Gets or sets a value indicating whether 是否拉取成功（HTTP 2xx 且地址能解析出至少一个）.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Gets or sets 可用地址（已归一化、去重）.
    /// </summary>
    public IReadOnlyList<string> Entries { get; set; } = [];

    /// <summary>
    /// Gets or sets 被拒的候选数（格式不认、解析不出主机端口）.
    /// </summary>
    public int Rejected { get; set; }

    /// <summary>
    /// Gets or sets 响应体字符数.
    /// </summary>
    public int BodyChars { get; set; }

    /// <summary>
    /// Gets or sets 实际跟随的重定向次数.
    /// </summary>
    /// <remarks>
    /// 跟随是自己做的（<c>AllowAutoRedirect=false</c>），每一跳都重新校验协议与主机白名单；
    /// 这个数字进日志和失败原因，便于区分"供应商换了域名"和"有人在把请求往别处引"。
    /// </remarks>
    public int Redirects { get; set; }

    /// <summary>
    /// Gets or sets 失败原因；成功为 null.
    /// </summary>
    public string? Error { get; set; }

    /// <summary>
    /// Gets or sets 拉取时刻（UTC）.
    /// </summary>
    public DateTime FetchedAtUtc { get; set; }
}

/// <summary>
/// 响应体解析结果.
/// </summary>
public sealed class ProxySupplierParseResult
{
    /// <summary>
    /// Gets or sets 可用地址（已归一化、去重）.
    /// </summary>
    public IReadOnlyList<string> Entries { get; set; } = [];

    /// <summary>
    /// Gets or sets 被拒的候选数.
    /// </summary>
    public int Rejected { get; set; }
}
