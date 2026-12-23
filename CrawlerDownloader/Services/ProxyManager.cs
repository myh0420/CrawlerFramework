// CrawlerDownloader/Services/ProxyManager.cs
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace CrawlerFramework.CrawlerDownloader.Services
{
    /// <summary>
    /// 代理服务器信息
    /// </summary>
    public class ProxyServer
    {
        /// <summary>
        /// 代理服务器主机名或IP地址
        /// </summary>
        public string Host { get; set; } = string.Empty;
        /// <summary>
        /// 代理服务器端口号
        /// </summary>
        public int Port { get; set; } = 8080;
        /// <summary>
        /// 代理服务器用户名
        /// </summary>
        public string Username { get; set; } = string.Empty;
        /// <summary>
        /// 代理服务器密码
        /// </summary>
        public string Password { get; set; } = string.Empty;
        /// <summary>
        /// 代理服务器协议，默认值为"http"
        /// </summary>
        public string Protocol { get; set; } = "http";
        /// <summary>
        /// 失败次数
        /// </summary>
        public int FailCount { get; set; }
        /// <summary>
        /// 成功次数
        /// </summary>
        public int SuccessCount { get; set; }
        /// <summary>
        /// 上次使用时间
        /// </summary>
        public DateTime LastUsed { get; set; }
        /// <summary>
        /// 上次失败时间
        /// </summary>
        public DateTime LastFailed { get; set; }
        /// <summary>
        /// 是否启用
        /// </summary>
        public bool IsEnabled { get; set; } = true;

        /// <summary>
        /// 最近一次成功请求的耗时（毫秒）
        /// </summary>
        public double LastLatencyMs { get; private set; }

        /// <summary>
        /// 平均耗时（毫秒）；没有样本时为 0，调用方不能把 0 当"最快"
        /// </summary>
        public double AverageLatencyMs => this.latencySamples == 0 ? 0 : this.latencySumMs / this.latencySamples;

        /// <summary>
        /// 是否有耗时样本
        /// </summary>
        public bool HasLatencySample => this.latencySamples > 0;

        /// <summary>
        /// 耗时样本数
        /// </summary>
        public int LatencySamples => this.latencySamples;

        private double latencySumMs;
        private int latencySamples;
        private readonly Lock latencyLock = new();

        /// <summary>
        /// 记一次成功请求的耗时，滚动平均
        /// </summary>
        /// <param name="elapsedMs">耗时（毫秒），非正数忽略.</param>
        public void RecordLatency(double elapsedMs)
        {
            if (elapsedMs <= 0 || double.IsNaN(elapsedMs) || double.IsInfinity(elapsedMs))
            {
                return;
            }

            lock (this.latencyLock)
            {
                this.LastLatencyMs = elapsedMs;
                this.latencySumMs += elapsedMs;
                this.latencySamples++;
            }
        }

        /// <summary>
        /// 代理服务器地址
        /// </summary>
        public string Address => $"{Protocol}://{Host}:{Port}";

        /// <summary>
        /// 成功率
        /// </summary>
        /// <returns>成功率，范围为0到1</returns>
        public double SuccessRate
        {
            get
            {
                var total = SuccessCount + FailCount;
                return total == 0 ? 0 : (double)SuccessCount / total;
            }
        }

        /// <summary>
        /// 创建 WebProxy 对象
        /// </summary>
        /// <returns>配置好的 WebProxy 对象</returns>
        public WebProxy ToWebProxy()
        {
            var proxy = new WebProxy(Host, Port);

            if (!string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password))
            {
                proxy.Credentials = new NetworkCredential(Username, Password);
            }

            return proxy;
        }
        /// <summary>
        /// 转换为字符串表示
        /// </summary>
        /// <returns>包含协议、主机、端口、成功次数、失败次数和成功率的字符串</returns>
        public override string ToString()
        {
            return $"{Protocol}://{Host}:{Port} (Success: {SuccessCount}, Fail: {FailCount}, Rate: {SuccessRate:P2})";
        }
    }

    /// <summary>
    /// 代理管理器
    /// </summary>
    public class ProxyManager
    {
        /// <summary>
        /// 内部 ILogger 实例
        /// </summary>
        private readonly ILogger? _logger;

        /// <summary>
        /// 初始化 <see cref="ProxyManager"/> 类的新实例.
        /// </summary>
        /// <param name="logger">可选的 ILogger 实例，用于日志记录.</param>
        public ProxyManager(ILogger? logger = null)
        {
            _logger = logger;
        }

        /// <summary>
        /// 代理服务器列表
        /// </summary>
        private readonly List<ProxyServer> _proxies = [];
        /// <summary>
        /// 随机数生成器
        /// </summary>
        private readonly Random _random = new();
        /// <summary>
        /// 锁对象，用于线程安全操作
        /// </summary>
        private readonly Lock _lockObject = new();
        /// <summary>
        /// 当前代理索引
        /// </summary>
        private int _currentIndex = -1;

        /// <summary>
        /// 粘性策略当前钉住的代理
        /// </summary>
        private ProxyServer? _stickyProxy;

        /// <summary>
        /// 代理轮换策略
        /// </summary>
        public ProxySelectionStrategy Strategy { get; set; } = ProxySelectionStrategy.RoundRobin;

        /// <summary>
        /// Gets or sets a value indicating whether 下载器是否真的在用代理（供 /proxies 端点如实回答）.
        /// </summary>
        public bool ProxyUsageEnabled { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether 代理不可用时放行直连（默认 false）.
        /// </summary>
        public bool AllowDirectFallback { get; set; }

        /// <summary>
        /// 添加代理服务器
        /// </summary>
        public void AddProxy(ProxyServer proxy)
        {
            lock (_lockObject)
            {
                if (!_proxies.Any(p => p.Address == proxy.Address))
                {
                    _proxies.Add(proxy);
                    _logger?.LogInformation("Added proxy: {Proxy}", proxy.Address);
                }
            }
        }

        /// <summary>
        /// 批量添加代理服务器
        /// </summary>
        public void AddProxies(IEnumerable<ProxyServer> proxies)
        {
            foreach (var proxy in proxies)
            {
                AddProxy(proxy);
            }
        }

        /// <summary>
        /// 从字符串添加代理（格式：host:port 或 protocol://host:port）
        /// </summary>
        public void AddProxyFromString(string proxyString, string? username = null, string? password = null)
        {
            try
            {
                var proxy = ParseProxyString(proxyString, username, password);
                if (proxy != null)
                {
                    AddProxy(proxy);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to parse proxy string: {ProxyString}", proxyString);
            }
        }

        /// <summary>
        /// 获取下一个可用的代理
        /// </summary>
        public ProxyServer? GetNextProxy()
        {
            lock (_lockObject)
            {
                if (_proxies.Count == 0)
                {
                    _logger?.LogDebug("No proxies available");
                    return null;
                }

                var availableProxies = _proxies.Where(p => p.IsEnabled).ToList();
                if (availableProxies.Count == 0)
                {
                    _logger?.LogWarning("No enabled proxies available");
                    return null;
                }

                ProxyServer? selectedProxy = null;

                switch (Strategy)
                {
                    case ProxySelectionStrategy.RoundRobin:
                        selectedProxy = GetRoundRobinProxy(availableProxies);
                        break;
                    case ProxySelectionStrategy.Random:
                        selectedProxy = GetRandomProxy(availableProxies);
                        break;
                    case ProxySelectionStrategy.BySuccessRate:
                        selectedProxy = GetBestSuccessRateProxy(availableProxies);
                        break;
                    case ProxySelectionStrategy.ByUsage:
                        selectedProxy = GetLeastUsedProxy(availableProxies);
                        break;
                    case ProxySelectionStrategy.ByLatency:
                        selectedProxy = GetFastestProxy(availableProxies);
                        break;
                    case ProxySelectionStrategy.Sticky:
                        selectedProxy = this.GetStickyProxy(availableProxies);
                        break;
                }

                if (selectedProxy != null)
                {
                    selectedProxy.LastUsed = DateTime.UtcNow;
                    _logger?.LogDebug("Selected proxy: {Proxy}", selectedProxy);
                }

                return selectedProxy;
            }
        }

        /// <summary>
        /// 轮询策略
        /// </summary>
        private ProxyServer GetRoundRobinProxy(List<ProxyServer> availableProxies)
        {
            // 先取再推进：原来的 (index + 1) % count 会让第一个代理永远拿不到首个请求，
            // 单代理时表现为"第一个请求用的是它"，多代理时表现为"列表第一项被系统性跳过"
            _currentIndex = (_currentIndex + 1) % availableProxies.Count;
            return availableProxies[_currentIndex];
        }

        /// <summary>
        /// 按实测延迟选：没样本的先试（否则永远只挑已知的），样本齐了挑最快的
        /// </summary>
        private static ProxyServer? GetFastestProxy(List<ProxyServer> availableProxies)
        {
            return availableProxies
                .OrderBy(p => p.HasLatencySample ? 1 : 0)
                .ThenBy(p => p.HasLatencySample ? p.AverageLatencyMs : 0)
                .ThenBy(p => p.FailCount)
                .FirstOrDefault();
        }

        /// <summary>
        /// 粘性策略：钉住一个代理，直到它被禁用或失败换掉
        /// </summary>
        private ProxyServer? GetStickyProxy(List<ProxyServer> availableProxies)
        {
            if (this._stickyProxy != null && this._stickyProxy.IsEnabled && availableProxies.Contains(this._stickyProxy))
            {
                return this._stickyProxy;
            }

            this._stickyProxy = availableProxies
                .OrderByDescending(p => p.SuccessRate)
                .ThenBy(p => p.FailCount)
                .FirstOrDefault();

            return this._stickyProxy;
        }

        /// <summary>
        /// 随机策略
        /// </summary>
        private ProxyServer GetRandomProxy(List<ProxyServer> availableProxies)
        {
            var index = _random.Next(availableProxies.Count);
            return availableProxies[index];
        }

        /// <summary>
        /// 按成功率选择
        /// </summary>
        private static ProxyServer? GetBestSuccessRateProxy(List<ProxyServer> availableProxies)
        {
            return availableProxies
                .OrderByDescending(p => p.SuccessRate)
                .ThenBy(p => p.FailCount)
                .FirstOrDefault();
        }

        /// <summary>
        /// 按使用频率选择（最少使用）
        /// </summary>
        private static ProxyServer? GetLeastUsedProxy(List<ProxyServer> availableProxies)
        {
            return availableProxies
                .OrderBy(p => p.LastUsed)
                .ThenBy(p => p.SuccessCount)
                .FirstOrDefault();
        }

        /// <summary>
        /// 记录代理成功
        /// </summary>
        /// <param name="proxy">代理.</param>
        /// <param name="elapsedMs">本次请求耗时（毫秒），0 表示不记延迟样本.</param>
        public void RecordSuccess(ProxyServer proxy, double elapsedMs = 0)
        {
            if (proxy != null)
            {
                lock (_lockObject)
                {
                    proxy.SuccessCount++;
                    proxy.LastUsed = DateTime.UtcNow;
                    proxy.RecordLatency(elapsedMs);
                    _logger?.LogDebug("Recorded success for proxy: {Proxy}", proxy.Address);
                }
            }
        }

        /// <summary>
        /// 记录代理失败
        /// </summary>
        public void RecordFailure(ProxyServer proxy, string? reason = null)
        {
            if (proxy != null)
            {
                lock (_lockObject)
                {
                    proxy.FailCount++;
                    proxy.LastFailed = DateTime.UtcNow;

                    // 粘性策略下失败即换：钉着一个坏代理不放手，等于把失败率固定在 100%
                    if (ReferenceEquals(this._stickyProxy, proxy))
                    {
                        this._stickyProxy = null;
                    }

                    // 如果连续失败次数过多，暂时禁用代理
                    if (proxy.FailCount >= 5 && proxy.SuccessRate < 0.2)
                    {
                        proxy.IsEnabled = false;
                        _logger?.LogWarning("Disabled proxy due to poor performance: {Proxy}", proxy.Address);
                    }

                    _logger?.LogDebug("Recorded failure for proxy: {Proxy}, Reason: {Reason}",
                        proxy.Address, reason ?? "Unknown");
                }
            }
        }

        /// <summary>
        /// 启用所有代理
        /// </summary>
        public void EnableAllProxies()
        {
            lock (_lockObject)
            {
                foreach (var proxy in _proxies)
                {
                    proxy.IsEnabled = true;
                }
                _logger?.LogInformation("Enabled all {Count} proxies", _proxies.Count);
            }
        }

        /// <summary>
        /// 禁用代理
        /// </summary>
        public void DisableProxy(ProxyServer proxy)
        {
            if (proxy != null)
            {
                proxy.IsEnabled = false;
                if (ReferenceEquals(this._stickyProxy, proxy))
                {
                    this._stickyProxy = null;
                }

                _logger?.LogInformation("Disabled proxy: {Proxy}", proxy.Address);
            }
        }

        /// <summary>
        /// 移除代理
        /// </summary>
        public void RemoveProxy(ProxyServer proxy)
        {
            lock (_lockObject)
            {
                _proxies.Remove(proxy);
                if (ReferenceEquals(this._stickyProxy, proxy))
                {
                    this._stickyProxy = null;
                }

                _logger?.LogInformation("Removed proxy: {Proxy}", proxy.Address);
            }
        }

        /// <summary>
        /// 用配置里的地址列表替换现有代理（配置改了以后重建列表用）.
        /// </summary>
        /// <param name="proxyUrls">代理地址列表，空集合表示清空.</param>
        /// <returns>实际生效的代理数量.</returns>
        public int ReplaceProxies(IEnumerable<string> proxyUrls)
        {
            lock (_lockObject)
            {
                _proxies.Clear();
                _stickyProxy = null;
                _currentIndex = -1;
            }

            foreach (var url in proxyUrls)
            {
                this.AddProxyFromString(url);
            }

            return this.GetAllProxies().Count;
        }

        /// <summary>
        /// 获取所有代理状态
        /// </summary>
        public IReadOnlyList<ProxyServer> GetAllProxies()
        {
            lock (_lockObject)
            {
                return _proxies.ToList().AsReadOnly();
            }
        }

        /// <summary>
        /// 获取可用代理数量
        /// </summary>
        public int GetAvailableProxyCount()
        {
            lock (_lockObject)
            {
                return _proxies.Count(p => p.IsEnabled);
            }
        }

        /// <summary>
        /// 解析代理字符串
        /// </summary>
        private static ProxyServer? ParseProxyString(string proxyString, string? username, string? password)
        {
            if (string.IsNullOrWhiteSpace(proxyString))
                return null;

            // 移除协议前缀（如果有）
            var cleanString = proxyString.Replace("http://", "").Replace("https://", "");

            var parts = cleanString.Split(':');
            if (parts.Length < 2)
                return null;

            var host = parts[0];
            if (!int.TryParse(parts[1], out int port))
                return null;

            // 检测协议
            var protocol = proxyString.StartsWith("https://") ? "https" : "http";

            return new ProxyServer
            {
                Host = host,
                Port = port,
                Username = username ?? string.Empty,
                Password = password ?? string.Empty,
                Protocol = protocol
            };
        }

        /// <summary>
        /// 创建使用代理的 HttpClientHandler
        /// </summary>
        public HttpClientHandler CreateHttpClientHandler(ProxyServer proxy)
        {
            var handler = new HttpClientHandler
            {
                UseProxy = proxy != null,
                Proxy = proxy?.ToWebProxy(),
                UseCookies = false,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5
            };

            return handler;
        }

        /// <summary>
        /// 测试代理是否可用
        /// </summary>
        public async Task<bool> TestProxyAsync(ProxyServer proxy, string testUrl = "http://www.google.com", int timeoutSeconds = 10)
        {
            if (proxy == null)
                return false;

            try
            {
                using var handler = CreateHttpClientHandler(proxy);
                using var client = new HttpClient(handler)
                {
                    Timeout = TimeSpan.FromSeconds(timeoutSeconds)
                };

                // 添加随机 User-Agent
                client.DefaultRequestHeaders.Add("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");

                var probeWatch = System.Diagnostics.Stopwatch.StartNew();
                var response = await client.GetAsync(testUrl, HttpCompletionOption.ResponseHeadersRead);
                probeWatch.Stop();
                var isSuccess = response.IsSuccessStatusCode;

                if (isSuccess)
                {
                    RecordSuccess(proxy, probeWatch.Elapsed.TotalMilliseconds);
                }
                else
                {
                    RecordFailure(proxy, $"HTTP {response.StatusCode}");
                }

                _logger?.LogDebug("Proxy test for {Proxy}: {Result}", proxy.Address, isSuccess ? "Success" : "Failed");
                return isSuccess;
            }
            catch (Exception ex)
            {
                RecordFailure(proxy, ex.Message);
                _logger?.LogDebug("Proxy test for {Proxy} failed: {Error}", proxy.Address, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 批量测试所有代理
        /// </summary>
        public async Task<List<ProxyServer>> TestAllProxiesAsync(string testUrl = "http://www.google.com", int timeoutSeconds = 10)
        {
            var workingProxies = new List<ProxyServer>();
            var proxies = GetAllProxies();

            _logger?.LogInformation("Testing {Count} proxies...", proxies.Count);

            var tasks = proxies.Select(async proxy =>
            {
                var isWorking = await TestProxyAsync(proxy, testUrl, timeoutSeconds);
                if (isWorking)
                {
                    lock (workingProxies)
                    {
                        workingProxies.Add(proxy);
                    }
                }
                return isWorking;
            });

            await Task.WhenAll(tasks);

            _logger?.LogInformation("Proxy test completed. {WorkingCount}/{TotalCount} proxies are working",
                workingProxies.Count, proxies.Count);

            return workingProxies;
        }
    }

    /// <summary>
    /// 代理选择策略
    /// </summary>
    public enum ProxySelectionStrategy
    {
        /// <summary>
        /// 轮询
        /// </summary>
        RoundRobin,

        /// <summary>
        /// 随机
        /// </summary>
        Random,

        /// <summary>
        /// 按成功率
        /// </summary>
        BySuccessRate,

        /// <summary>
        /// 按使用频率
        /// </summary>
        ByUsage,

        /// <summary>
        /// 按实测延迟（没有样本的先试）
        /// </summary>
        ByLatency,

        /// <summary>
        /// 粘性：钉住一个代理直到它失败或被禁用
        /// </summary>
        Sticky
    }
}