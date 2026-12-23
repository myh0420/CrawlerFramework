// <copyright file="AntiBotEvasionService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.AntiBot;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerInterFaces.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// 反爬规避服务，用于管理反爬应对策略.
/// </summary>
public class AntiBotEvasionService : IAntiBotEvasionService
{
    /// <summary>
    /// 日志记录器实例.
    /// </summary>
    private readonly ILogger<AntiBotEvasionService> logger;

    /// <summary>
    /// 随机数生成器.
    /// </summary>
    private readonly Random random = new ();

    /// <summary>
    /// 常用浏览器的User-Agent列表.
    /// </summary>
    private readonly List<string> userAgents =
        [
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Firefox/119.0",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Edge/120.0.0.0",
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Edge/120.0.0.0",
            "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
            "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Firefox/119.0",
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0) AppleWebKit/537.36 (KHTML, like Gecko) Firefox/119.0",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:119.0) Gecko/20100101 Firefox/119.0",
        ];

    /// <summary>
    /// Cookie存储，用于管理不同域名的Cookie.
    /// </summary>
    /// <remarks>
    /// 用并发字典而不是 Dictionary：多个 worker 会同时在 ProcessResponseCookies 里写，
    /// 普通 Dictionary 并发写会抛 "Operations that change non-concurrent collections must have exclusive access"。
    /// </remarks>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CookieContainer> cookieContainers = new (StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 会话配置（初始 Cookie + 持久化开关）.
    /// </summary>
    private readonly CrawlerFramework.CrawlerEntity.Configuration.SessionConfig sessionConfig;

    /// <summary>
    /// Cookie 文件路径（相对路径按进程工作目录解析）.
    /// </summary>
    private readonly string cookieFilePath;

    /// <summary>
    /// 落盘串行化：并发 Set-Cookie 时不能让两个写同时动同一个文件.
    /// </summary>
    private readonly SemaphoreSlim cookieFileGate = new (1, 1);

    /// <summary>
    /// 是否有未落盘的改动（1 = 有）.
    /// </summary>
    private int dirty;

    /// <summary>
    /// 上次落盘时间（UTC）.
    /// </summary>
    private DateTime? lastSavedAtUtc;

    /// <summary>
    /// 上次从文件恢复的时间（UTC）.
    /// </summary>
    private DateTime? lastLoadedAtUtc;

    /// <summary>
    /// 启动时从配置注入的 Cookie 条数.
    /// </summary>
    private int seededCount;

    /// <summary>
    /// 是否已完成"初始注入 + 文件恢复".
    /// </summary>
    private bool sessionLoaded;

    /// <summary>
    /// 会话加载的互斥（多 worker 首次同时发请求时只加载一次）.
    /// </summary>
    private readonly object sessionLoadLock = new ();

    /// <summary>
    /// 表示反爬规避服务是否已初始化.
    /// </summary>
    private bool isInitialized = false;

    /// <summary>
    /// JSON 序列化选项：Cookie 文件是给人看和手工改的，留缩进.
    /// </summary>
    private static readonly System.Text.Json.JsonSerializerOptions CookieJsonOptions = new ()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="AntiBotEvasionService"/> class.
    /// 初始化 <see cref="AntiBotEvasionService"/> 类的新实例.
    /// </summary>
    /// <param name="logger">日志记录器实例.如果为null，则使用默认的LoggerFactory创建新实例.</param>
    /// <param name="sessionConfig">会话配置（未注入时按"不持久化、不注入初始 Cookie"处理）.</param>
    public AntiBotEvasionService(
        ILogger<AntiBotEvasionService>? logger,
        CrawlerFramework.CrawlerEntity.Configuration.SessionConfig? sessionConfig = null)
    {
        this.logger = logger ?? NullLogger<AntiBotEvasionService>.Instance;
        this.sessionConfig = sessionConfig ?? new CrawlerFramework.CrawlerEntity.Configuration.SessionConfig();
        this.cookieFilePath = string.IsNullOrWhiteSpace(this.sessionConfig.CookieFile)
            ? System.IO.Path.Combine("metadata", "cookies.json")
            : this.sessionConfig.CookieFile!;
    }

    /// <summary>
    /// 为HTTP请求配置反爬规避策略.
    /// </summary>
    /// <param name="request">要配置的HTTP请求.</param>
    /// <param name="url">请求的URL.</param>
    public void ConfigureRequest(HttpRequestMessage request, string url)
    {
        this.EnsureSessionLoaded();

        // 设置随机User-Agent
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.ParseAdd(this.GetRandomUserAgent());

        // 添加常见的浏览器头信息
        AddBrowserHeaders(request);

        // 配置Cookie
        this.ConfigureCookies(request, url);

        this.logger.LogDebug("Request configured with anti-bot evasion strategies: {Url}", url);
    }

    /// <summary>
    /// 获取随机的User-Agent字符串.
    /// </summary>
    /// <returns>随机的User-Agent字符串.</returns>
    public string GetRandomUserAgent()
    {
        int index = this.random.Next(0, this.userAgents.Count);
        return this.userAgents[index];
    }

    /// <summary>
    /// 执行随机延迟，模拟人类用户的行为.
    /// </summary>
    /// <param name="minDelayMs">最小延迟时间（毫秒）.</param>
    /// <param name="maxDelayMs">最大延迟时间（毫秒）.</param>
    /// <returns>表示异步操作的任务.</returns>
    public async Task RandomDelayAsync(int minDelayMs = 1000, int maxDelayMs = 5000)
    {
        int delay = this.random.Next(minDelayMs, maxDelayMs);
        await Task.Delay(delay);
        this.logger.LogDebug("Random delay applied: {Delay}ms", delay);
    }

    /// <summary>
    /// 根据检测结果应用相应的反爬策略.
    /// </summary>
    /// <param name="result">反爬检测结果.</param>
    /// <returns>表示异步操作的任务.</returns>
    public async Task ApplyStrategyAsync(AntiBotDetectionResult result)
    {
        if (result.IsBlocked)
        {
            this.logger.LogWarning("Applying anti-bot evasion strategy: {Reason}", result.BlockReason);

            // 根据不同的检测结果应用不同的策略
            if (result.RetryAfterSeconds > 0)
            {
                // 如果有明确的重试时间，使用该时间
                await Task.Delay(result.RetryAfterSeconds * 1000);
                this.logger.LogDebug("Applied retry delay: {Delay}s", result.RetryAfterSeconds);
            }
            else
            {
                // 否则使用随机延迟
                await this.RandomDelayAsync(3000, 10000);
            }

            // 其他策略可以根据SuggestedAction来应用
            if (result.SuggestedAction.Contains("cookie", StringComparison.OrdinalIgnoreCase))
            {
                // 清理或重置Cookie
                this.ResetCookies();

                // 重置也要落盘：否则下次启动又从文件里把被封的 Cookie 捡回来
                this.ScheduleSave();
                this.logger.LogDebug("Cookies reset as per strategy");
            }
        }
    }

    /// <summary>
    /// 处理响应中的Cookie，将它们保存到Cookie容器中.
    /// </summary>
    /// <param name="response">HTTP响应消息.</param>
    /// <param name="url">请求的URL.</param>
    public void ProcessResponseCookies(HttpResponseMessage response, string url)
    {
        this.EnsureSessionLoaded();

        try
        {
            var uri = new Uri(url);
            var cookieContainer = this.GetOrCreateContainer(uri.Host);
            var added = 0;

            // 处理Set-Cookie头
            if (response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
            {
                foreach (var setCookieHeader in setCookieHeaders)
                {
                    // 将Set-Cookie头解析并添加到Cookie容器
                    cookieContainer.SetCookies(uri, setCookieHeader);
                    added++;
                    this.logger.LogDebug("Added cookie from Set-Cookie header: {Cookie}", setCookieHeader);
                }
            }

            // 只有真的收到新 Cookie 才触发落盘：否则每个 200 响应都要写一次文件
            if (added > 0)
            {
                this.ScheduleSave();
            }
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to process response cookies for URL: {Url}", url);
        }
    }

    /// <inheritdoc/>
    public Task InitializeAsync()
    {
        if (!this.isInitialized)
        {
            this.EnsureSessionLoaded();
            this.isInitialized = true;
            this.logger.LogDebug("AntiBotEvasionService initialized successfully");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 首次真正要用 Cookie 时再把"初始注入 + 文件恢复"做掉.
    /// </summary>
    /// <remarks>
    /// 不能只靠 <see cref="InitializeAsync"/>：这个服务是直接注入下载器的，引擎并不会替它调初始化，
    /// 结果就是"文件明明存在、重启后一条都没恢复"（实测）。这里用同步读一次文件（几百字节），
    /// 避免在请求路径上出现同步等异步的死锁风险。
    /// </remarks>
    private void EnsureSessionLoaded()
    {
        if (this.sessionLoaded)
        {
            return;
        }

        lock (this.sessionLoadLock)
        {
            if (this.sessionLoaded)
            {
                return;
            }

            // 先置位：加载失败（文件坏、权限不足）也不该每页重试一遍
            this.sessionLoaded = true;
            this.ApplySeedCookies();
            this.LoadCookiesFromFile();
        }
    }

    /// <inheritdoc/>
    /// <summary>
    /// 关闭反爬规避服务，释放资源.
    /// </summary>
    /// <returns>表示异步操作的任务.</returns>
    public async Task ShutdownAsync()
    {
        if (this.isInitialized)
        {
            // 先落盘再清内存：进程退出是"重启后还能接着用"的唯一一次机会，
            // 顺序反了就等于把这一轮拿到的续期 Cookie 全丢了。
            await this.SaveCookiesAsync();

            this.isInitialized = false;
            this.cookieContainers.Clear();
            this.logger.LogDebug("AntiBotEvasionService shutdown successfully");
        }
    }

    /// <summary>
    /// 为请求添加常见的浏览器头信息.
    /// </summary>
    /// <param name="request">要添加头信息的HTTP请求.</param>
    private static void AddBrowserHeaders(HttpRequestMessage request)
    {
        // 添加Accept头
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
        request.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br");
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.5");

        // 添加其他常见头
        request.Headers.Connection.ParseAdd("keep-alive");
        request.Headers.Add("Upgrade-Insecure-Requests", "1");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
    }

    /// <summary>
    /// 为请求配置Cookie.
    /// </summary>
    /// <param name="request">要配置Cookie的HTTP请求.</param>
    /// <param name="url">请求的URL.</param>
    private void ConfigureCookies(HttpRequestMessage request, string url)
    {
        try
        {
            var uri = new Uri(url);
            var host = uri.Host;

            // 获取或创建该域名的Cookie容器
            var cookieContainer = this.GetOrCreateContainer(host);

            // 从Cookie容器中获取Cookie并添加到请求头
            var cookieHeader = cookieContainer.GetCookieHeader(uri);
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                request.Headers.Add("Cookie", cookieHeader);
                this.logger.LogDebug("Added cookies to request: {Cookies}", cookieHeader);
            }

            this.logger.LogDebug("Using cookie container for host: {Host}", host);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to configure cookies for URL: {Url}", url);
        }
    }

    /// <summary>
    /// 重置所有Cookie容器.
    /// </summary>
    private void ResetCookies()
    {
        this.cookieContainers.Clear();
        this.logger.LogDebug("All cookie containers reset");
    }

    /// <summary>
    /// 取或建某主机的 Cookie 容器.
    /// </summary>
    /// <param name="host">主机名.</param>
    /// <returns>该主机的容器.</returns>
    private CookieContainer GetOrCreateContainer(string host)
    {
        return this.cookieContainers.GetOrAdd(host, _ => new CookieContainer());
    }

    /// <summary>
    /// 把配置里的初始 Cookie 贴进容器.
    /// </summary>
    private void ApplySeedCookies()
    {
        foreach (var pair in this.sessionConfig.SeedCookies)
        {
            var host = pair.Key;
            var header = pair.Value;
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(header))
            {
                continue;
            }

            try
            {
                // 配置里贴进来的是一整段 **Cookie 请求头**（"a=1; b=2"），不是 Set-Cookie。
                // 直接交给 SetCookies 会被当成"第一个 Cookie + 一串属性"，第二个起就丢了——必须自己按 ';' 拆。
                var host2 = new Uri($"http://{host.Trim()}/").Host;
                var container = this.GetOrCreateContainer(host2);
                var count = 0;

                foreach (var segment in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var separator = segment.IndexOf('=');
                    if (separator <= 0)
                    {
                        this.logger.LogWarning("Ignoring malformed cookie segment {Segment} for host {Host}", segment, host2);
                        continue;
                    }

                    var name = segment[..separator].Trim();
                    var value = segment[(separator + 1)..].Trim();
                    container.Add(new Cookie(name, value, "/", host2));
                    count++;
                }

                this.seededCount += count;
                this.logger.LogInformation("Seeded {Count} cookie(s) for {Host} from configuration", count, host2);
            }
            catch (Exception ex)
            {
                // 贴错一行不该拖垮整个反爬服务：其余域名的 Cookie 照用
                this.logger.LogWarning(ex, "Failed to seed cookies for host {Host}", host);
            }
        }
    }

    /// <summary>
    /// 从文件恢复 Cookie（同步；只在首次用时执行一次）.
    /// </summary>
    private void LoadCookiesFromFile()
    {
        if (!this.sessionConfig.PersistCookies)
        {
            return;
        }

        var path = System.IO.Path.GetFullPath(this.cookieFilePath);
        if (!System.IO.File.Exists(path))
        {
            this.logger.LogInformation("Cookie file not found, starting with an empty jar: {Path}", path);
            return;
        }

        try
        {
            var json = System.IO.File.ReadAllText(path);
            var file = System.Text.Json.JsonSerializer
                .Deserialize<CookieSessionFile>(json, CookieJsonOptions);

            if (file?.Cookies == null)
            {
                return;
            }

            var loaded = 0;
            var expired = 0;
            foreach (var record in file.Cookies)
            {
                if (string.IsNullOrWhiteSpace(record.Host) || string.IsNullOrWhiteSpace(record.Name))
                {
                    continue;
                }

                // 过期的不复活：文件是上一轮写的，里面躺着的失效凭据只会让请求被当成"已登出"
                if (record.ExpiresAtUtc.HasValue && record.ExpiresAtUtc.Value <= DateTime.UtcNow)
                {
                    expired++;
                    continue;
                }

                var cookie = new Cookie(
                    record.Name,
                    record.Value ?? string.Empty,
                    string.IsNullOrWhiteSpace(record.Path) ? "/" : record.Path,
                    record.Host)
                {
                    Secure = record.Secure,
                    HttpOnly = record.HttpOnly,
                };

                if (record.ExpiresAtUtc.HasValue)
                {
                    cookie.Expires = record.ExpiresAtUtc.Value;
                }

                this.GetOrCreateContainer(record.Host).Add(cookie);
                loaded++;
            }

            this.lastLoadedAtUtc = DateTime.UtcNow;
            this.logger.LogInformation(
                "Loaded {Loaded} cookie(s) from {Path} ({Expired} expired skipped, saved at {SavedAt})",
                loaded,
                path,
                expired,
                file.SavedAtUtc?.ToString("u") ?? "unknown");
        }
        catch (Exception ex)
        {
            // 文件坏了就当没有：一个手改坏的 JSON 不该让爬虫起不来
            this.logger.LogWarning(ex, "Failed to load cookies from {Path}, continuing with an empty jar", path);
        }
    }

    /// <summary>
    /// 标记有改动并异步落盘（不阻塞抓取线程）.
    /// </summary>
    private void ScheduleSave()
    {
        if (!this.sessionConfig.PersistCookies)
        {
            return;
        }

        Interlocked.Exchange(ref this.dirty, 1);
        _ = Task.Run(async () =>
        {
            try
            {
                await this.SaveCookiesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Background cookie save failed");
            }
        });
    }

    /// <inheritdoc/>
    public async Task SaveCookiesAsync()
    {
        if (!this.sessionConfig.PersistCookies)
        {
            return;
        }

        await this.cookieFileGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var path = System.IO.Path.GetFullPath(this.cookieFilePath);
            var directory = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                System.IO.Directory.CreateDirectory(directory);
            }

            var payload = new CookieSessionFile
            {
                SavedAtUtc = DateTime.UtcNow,
                Cookies = this.BuildCookieRecords(),
            };

            // 原子写：先写同目录临时文件再改名，半截文件不会被下一次启动当成有效 Cookie 文件
            var temp = path + ".tmp";
            var json = System.Text.Json.JsonSerializer.Serialize(payload, CookieJsonOptions);
            await System.IO.File.WriteAllTextAsync(temp, json, new System.Text.UTF8Encoding(false)).ConfigureAwait(false);
            System.IO.File.Move(temp, path, overwrite: true);

            Interlocked.Exchange(ref this.dirty, 0);
            this.lastSavedAtUtc = payload.SavedAtUtc;
            this.logger.LogDebug("Saved {Count} cookie(s) to {Path}", payload.Cookies.Count, path);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Failed to save cookies to {Path}", this.cookieFilePath);
        }
        finally
        {
            this.cookieFileGate.Release();
        }
    }

    /// <inheritdoc/>
    public Task<CookieSessionSnapshot> GetCookieSnapshotAsync()
    {
        // 快照也要触发一次加载：运维打开 /session/cookies 想知道"重启后还在不在"，
        // 如果这里不加载，答案永远是 0 条，看起来像持久化没生效。
        this.EnsureSessionLoaded();

        var snapshot = new CookieSessionSnapshot
        {
            PersistEnabled = this.sessionConfig.PersistCookies,
            CookieFile = this.sessionConfig.PersistCookies ? System.IO.Path.GetFullPath(this.cookieFilePath) : null,
            LastSavedAtUtc = this.lastSavedAtUtc,
            LastLoadedAtUtc = this.lastLoadedAtUtc,
            SeededCount = this.seededCount,
        };

        foreach (var pair in this.cookieContainers)
        {
            var cookies = pair.Value.GetAllCookies()
                .Cast<Cookie>()
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => new CookieSessionEntry
                {
                    Name = c.Name,
                    Path = c.Path,
                    ExpiresAtUtc = c.Expires == DateTime.MinValue ? null : c.Expires.ToUniversalTime(),
                    Secure = c.Secure,
                    HttpOnly = c.HttpOnly,
                    ValueLength = c.Value?.Length ?? 0,
                })
                .ToList();

            if (cookies.Count > 0)
            {
                snapshot.Hosts.Add(new CookieSessionHost { Host = pair.Key, Cookies = cookies });
            }
        }

        snapshot.Hosts = snapshot.Hosts.OrderBy(h => h.Host, StringComparer.OrdinalIgnoreCase).ToList();
        snapshot.HostCount = snapshot.Hosts.Count;
        snapshot.CookieCount = snapshot.Hosts.Sum(h => h.Cookies.Count);
        return Task.FromResult(snapshot);
    }

    /// <inheritdoc/>
    public async Task<int> ClearCookiesAsync(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            this.ResetCookies();
        }
        else
        {
            this.cookieContainers.TryRemove(host.Trim(), out _);
        }

        if (!this.sessionConfig.PersistCookies)
        {
            return this.cookieContainers.Count;
        }

        // 清空后立刻落盘，文件里不该还留着刚被否掉的登录态
        await this.SaveCookiesAsync().ConfigureAwait(false);
        return this.cookieContainers.Count;
    }

    /// <summary>
    /// 把内存里的 Cookie 拍成可落盘的记录（过期的不写）.
    /// </summary>
    /// <returns>Cookie 记录列表.</returns>
    private List<CookieRecord> BuildCookieRecords()
    {
        var now = DateTime.UtcNow;
        var records = new List<CookieRecord>();

        foreach (var pair in this.cookieContainers)
        {
            foreach (Cookie cookie in pair.Value.GetAllCookies())
            {
                if (cookie.Expires != DateTime.MinValue && cookie.Expires.ToUniversalTime() <= now)
                {
                    continue;
                }

                records.Add(new CookieRecord
                {
                    Host = pair.Key,
                    Name = cookie.Name,
                    Value = cookie.Value,
                    Path = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
                    ExpiresAtUtc = cookie.Expires == DateTime.MinValue ? null : cookie.Expires.ToUniversalTime(),
                    Secure = cookie.Secure,
                    HttpOnly = cookie.HttpOnly,
                });
            }
        }

        return records;
    }

    /// <summary>
    /// Cookie 文件结构（手改友好：缩进 + camelCase）.
    /// </summary>
    private sealed class CookieSessionFile
    {
        public DateTime? SavedAtUtc { get; set; }

        public List<CookieRecord> Cookies { get; set; } = [];
    }

    /// <summary>
    /// 单条 Cookie 的落盘记录（含值，文件本身就是凭据）.
    /// </summary>
    private sealed class CookieRecord
    {
        public string Host { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string? Value { get; set; }

        public string? Path { get; set; }

        public DateTime? ExpiresAtUtc { get; set; }

        public bool Secure { get; set; }

        public bool HttpOnly { get; set; }
    }
}