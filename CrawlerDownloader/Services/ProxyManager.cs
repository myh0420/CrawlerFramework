// CrawlerDownloader/Services/ProxyManager.cs
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerEntity.Configuration;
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

        /// <summary>
        /// 上次健康探测时间（UTC）；从未探测为 <see cref="DateTime.MinValue"/>.
        /// </summary>
        public DateTime LastProbeAt { get; private set; }

        /// <summary>
        /// 上次探测是否成功；null 表示从未探测过（≠失败）.
        /// </summary>
        public bool? LastProbeSuccess { get; private set; }

        /// <summary>
        /// 连续探测失败次数；探测成功清零. 用来区分"这次刚好被限流"和"这个代理彻底死了".
        /// </summary>
        public int ProbeFailCount { get; private set; }

        /// <summary>
        /// 连续探测成功次数（自上次失败/禁用/复活起）.
        /// </summary>
        /// <remarks>
        /// 复活看的是"连续成功几轮"而不是"这一轮成功"：单次成功就放回池子是抖动代理的温床，
        /// 会出现"禁用—复活—禁用"每分钟循环一次，日志被刷满、抓取成功率来回跳。
        /// </remarks>
        public int ProbeSuccessStreak { get; private set; }

        /// <summary>
        /// 当前这一刻复活需要连续成功几轮（由 <see cref="ProxyManager"/> 按复活次数递增算出来）.
        /// </summary>
        public int ReviveRequiredSuccesses { get; private set; }

        /// <summary>
        /// 被巡检复活（重新启用）的次数.
        /// </summary>
        public int ReviveCount { get; private set; }

        /// <summary>
        /// 上次探测的失败原因（截断到 200 字符）；探测成功清空.
        /// </summary>
        public string LastProbeError { get; private set; } = string.Empty;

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
        /// 记一次探测结果（只动探测状态，不碰流量计数）.
        /// </summary>
        /// <param name="success">是否成功.</param>
        /// <param name="error">失败原因，成功时忽略.</param>
        internal void RecordProbe(bool success, string? error)
        {
            this.LastProbeAt = DateTime.UtcNow;
            this.LastProbeSuccess = success;

            if (success)
            {
                this.ProbeFailCount = 0;
                this.ProbeSuccessStreak++;
                this.LastProbeError = string.Empty;
                return;
            }

            this.ProbeFailCount++;
            this.ProbeSuccessStreak = 0;
            this.LastProbeError = string.IsNullOrEmpty(error)
                ? string.Empty
                : (error.Length <= 200 ? error : error[..200]);
        }

        /// <summary>
        /// 把"连续成功"重新计数（被真实抓取打到禁用时调用）.
        /// </summary>
        /// <remarks>
        /// 不清零会出大问题：一个代理健康跑了很久，<see cref="ProbeSuccessStreak"/> 早就攒到几十，
        /// 之后被流量打到禁用，下一轮探测一成功就立刻满足门槛被复活——迟滞等于没做。
        /// 迟滞的语义必须是"**禁用之后**连续成功几轮"，不是"历史上总共成功过多少轮"。
        /// </remarks>
        internal void ResetProbeStreak()
        {
            this.ProbeSuccessStreak = 0;
        }

        /// <summary>
        /// 设置当前复活门槛（由 <see cref="ProxyManager"/> 算，便于 <c>/proxies</c> 如实回答"还差几次"）.
        /// </summary>
        /// <param name="required">需要的连续成功轮数.</param>
        internal void SetReviveRequirement(int required)
        {
            this.ReviveRequiredSuccesses = required < 1 ? 1 : required;
        }

        /// <summary>
        /// 探测成功后复活：重新启用并清掉失败窗口.
        /// </summary>
        /// <remarks>
        /// 必须清 <see cref="FailCount"/>：自动禁用条件是 <c>FailCount&gt;=5 &amp;&amp; SuccessRate&lt;0.2</c>，
        /// 只把 <c>IsEnabled</c> 翻回 true 的话，复活后第一次失败就会立刻再被禁用，复活等于装饰。
        /// 历史并没有被抹掉——<see cref="ReviveCount"/> 记着复活过几次，<see cref="SuccessCount"/> 也保留。
        /// </remarks>
        internal void Revive()
        {
            this.ReviveCount++;
            this.FailCount = 0;
            this.ProbeFailCount = 0;
            this.ProbeSuccessStreak = 0;
            this.LastProbeError = string.Empty;
            this.IsEnabled = true;
        }

        /// <summary>
        /// 代理服务器地址
        /// </summary>
        public string Address => $"{Protocol}://{Host}:{Port}";

        /// <summary>
        /// 是否是 SOCKS 代理（socks4 / socks4a / socks5）
        /// </summary>
        public bool IsSocks => Protocol.StartsWith("socks", StringComparison.OrdinalIgnoreCase);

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
            // SOCKS 只能从 URI 构造：WebProxy(host, port) 一律按 HTTP 代理处理，
            // 用它会对着 SOCKS 端口发 CONNECT 明文，表现是"代理连上了但每个请求都失败"
            var proxy = this.IsSocks
                ? new WebProxy(new Uri(this.Address))
                : new WebProxy(this.Host, this.Port);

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
        /// Gets or sets 复活所需的连续探测成功轮数（基础值，clamp 到 1~<see cref="MaxReviveSuccesses"/>）.
        /// </summary>
        /// <remarks>
        /// 默认 2：单轮成功就复活等于没有迟滞，抖动代理会把"禁用—复活"刷成周期性事件。
        /// </remarks>
        public int ReviveAfterSuccesses { get; set; } = DefaultReviveSuccesses;

        /// <summary>
        /// 复活门槛的上限：连续成功这么多次还没回池，说明它本来就不该回池.
        /// </summary>
        public const int MaxReviveSuccesses = 5;

        /// <summary>
        /// 复活门槛的默认基础值.
        /// </summary>
        public const int DefaultReviveSuccesses = 2;

        /// <summary>
        /// 由供应商列表带进来的地址（归一化后，不含凭据）.
        /// </summary>
        /// <remarks>
        /// 单独记一份是为了让"配置里的静态列表"和"供应商下发的动态列表"能共存：
        /// 巡检每轮都会按配置对齐池子，如果不知道哪些是供应商给的，就会把刚拉下来的代理全部清掉。
        /// </remarks>
        private readonly List<string> _supplierAddresses = [];

        /// <summary>
        /// Gets 当前由供应商提供的代理地址（归一化，副本）.
        /// </summary>
        public IReadOnlyList<string> SupplierAddresses
        {
            get
            {
                lock (_lockObject)
                {
                    return _supplierAddresses.ToList().AsReadOnly();
                }
            }
        }

        /// <summary>
        /// 用供应商下发的一批地址更新池子：保留仍在列表里的实例（成败计数、延迟样本、探测状态都不丢），
        /// 移除已不在列表里的，补上新出现的.
        /// </summary>
        /// <remarks>
        /// 语义是"续期"而不是"重置"：供应商列表每次重拉都会换掉一部分出口，
        /// 若整池重建，那些一直没变的好代理的成功率与延迟样本会被一起抹掉，
        /// 按成功率/按延迟的轮换策略就永远学不到东西。
        /// </remarks>
        /// <param name="supplierUrls">供应商返回的地址列表.</param>
        /// <returns>本次对齐结果.</returns>
        public ProxyPoolSyncResult ApplySupplierProxies(IEnumerable<string> supplierUrls)
        {
            ArgumentNullException.ThrowIfNull(supplierUrls);

            var normalized = NormalizeDistinct(supplierUrls);

            List<string> staticAddresses;
            lock (_lockObject)
            {
                var supplierSet = new HashSet<string>(_supplierAddresses, StringComparer.OrdinalIgnoreCase);
                staticAddresses = _proxies
                    .Select(proxy => proxy.Address)
                    .Where(address => !supplierSet.Contains(address))
                    .ToList();
            }

            var result = this.SyncProxies(staticAddresses.Concat(normalized));

            lock (_lockObject)
            {
                _supplierAddresses.Clear();
                _supplierAddresses.AddRange(normalized);
            }

            if (result.Added > 0 || result.Removed > 0)
            {
                _logger?.LogInformation(
                    "代理池按供应商列表对齐：新增 {Added}，移除 {Removed}，保留 {Kept}，共 {Total}",
                    result.Added,
                    result.Removed,
                    result.Kept,
                    result.Total);
            }

            return result;
        }

        /// <summary>
        /// 把池子对齐到给定地址集合：同一地址保留原实例，其余增删.
        /// </summary>
        /// <param name="desiredUrls">期望的地址集合（顺序即轮询顺序）.</param>
        /// <returns>本次对齐结果.</returns>
        public ProxyPoolSyncResult SyncProxies(IEnumerable<string> desiredUrls)
        {
            ArgumentNullException.ThrowIfNull(desiredUrls);

            // 按完整地址（含协议与凭据）解析，再按"协议://主机:端口"去重：
            // 只拿归一化字符串去重会把 host:port:user:pass 里的凭据丢掉，
            // 池子里于是多出一个"看着对、其实没密码"的代理
            var desired = new List<ProxyServer>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var url in desiredUrls)
            {
                var parsed = ParseProxyString(url, null, null);
                if (parsed == null || !seen.Add(parsed.Address))
                {
                    continue;
                }

                desired.Add(parsed);
            }

            lock (_lockObject)
            {
                var existing = new Dictionary<string, ProxyServer>(StringComparer.OrdinalIgnoreCase);
                foreach (var proxy in _proxies)
                {
                    existing[proxy.Address] = proxy;
                }

                var ordered = new List<ProxyServer>(desired.Count);
                var added = 0;
                foreach (var candidate in desired)
                {
                    if (existing.Remove(candidate.Address, out var proxy))
                    {
                        ordered.Add(proxy);
                        continue;
                    }

                    ordered.Add(candidate);
                    added++;
                }

                // 剩下没被认领的就是"已不在期望集合里"的
                var removed = existing.Count;
                _proxies.Clear();
                _proxies.AddRange(ordered);

                if (this._stickyProxy != null && !ordered.Contains(this._stickyProxy))
                {
                    this._stickyProxy = null;
                }

                _currentIndex = ordered.Count == 0 ? -1 : Math.Min(_currentIndex, ordered.Count - 1);

                return new ProxyPoolSyncResult
                {
                    Added = added,
                    Removed = removed,
                    Kept = ordered.Count - added,
                    Total = ordered.Count,
                };
            }
        }

        /// <summary>
        /// 归一化并去重（保序），解析不出的地址丢弃.
        /// </summary>
        private static List<string> NormalizeDistinct(IEnumerable<string> urls)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var url in urls)
            {
                var address = NormalizeProxyAddress(url);
                if (string.IsNullOrEmpty(address) || !seen.Add(address))
                {
                    continue;
                }

                result.Add(address);
            }

            return result;
        }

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

                    // 如果连续失败次数过多，暂时禁用代理。
                    // 必须判 IsEnabled：条件一旦成立会一直成立，每次失败都打一遍"已禁用"，
                    // 日志里看着像反复禁用了好几次，实际只发生过一次
                    if (proxy.IsEnabled && proxy.FailCount >= 5 && proxy.SuccessRate < 0.2)
                    {
                        proxy.IsEnabled = false;

                        // 迟滞的起点是"被禁用那一刻"：历史上攒的连续成功次数必须清零，
                        // 否则下一轮探测一成功就直接满足门槛，迟滞等于没做
                        proxy.ResetProbeStreak();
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

                // 手工禁用同样从零开始算连续成功：否则"探测里攒的连胜"会让它在下一轮就被自动复活，
                // 运维手动关掉一个坏代理，几分钟后它自己回来了
                proxy.ResetProbeStreak();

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
        /// 把配置里的代理地址归一化成池子里用的地址（<c>协议://主机:端口</c>，不含凭据）.
        /// </summary>
        /// <remarks>
        /// 给"配置里的地址和池子里的是不是同一批"这类比较用：归一化口径必须和真正建池子的地方一致，
        /// 否则巡检每轮都会误判成"列表变了"而重建池子（清掉成败计数与延迟样本）。
        /// </remarks>
        /// <param name="proxyUrl">配置里的地址.</param>
        /// <returns>归一化地址；解析不出时 null.</returns>
        public static string? NormalizeProxyAddress(string proxyUrl)
        {
            return ParseProxyString(proxyUrl, null, null)?.Address;
        }

        /// <summary>
        /// 解析代理字符串
        /// </summary>
        internal static ProxyServer? ParseProxyString(string proxyString, string? username, string? password)
        {
            // 解析口径统一在 ProxyAddress（配置校验器也用同一份），
            // 免得"校验器认、池子不认"或者反过来
            if (!ProxyAddress.TryParse(proxyString, out var parsed, out _) || parsed == null)
            {
                return null;
            }

            // 显式传入的账号优先于地址里夹带的凭据
            return new ProxyServer
            {
                Host = parsed.Host,
                Port = parsed.Port,
                Username = string.IsNullOrEmpty(username) ? parsed.UserName : username,
                Password = string.IsNullOrEmpty(password) ? parsed.Password : password,
                Protocol = parsed.Scheme,
            };
        }

        /// <summary>
        /// 创建使用代理的 HttpClientHandler
        /// </summary>
        /// <summary>
        /// 创建带指定代理的 HttpClientHandler.
        /// </summary>
        /// <param name="proxy">代理服务器；为 null 时走直连.</param>
        /// <param name="allowAutoRedirect">
        /// 是否由 handler 自动跟随重定向。默认 true（robots.txt 抓取、代理健康探测都靠它）；
        /// 抓页面的下载器传 false，改由 <see cref="AdvancedDownloader"/> 自己跟，
        /// 否则"本轮不跟随重定向"这个配置在 handler 这层就被无视了。
        /// </param>
        /// <returns>Handler.</returns>
        public HttpClientHandler CreateHttpClientHandler(ProxyServer proxy, bool allowAutoRedirect = true)
        {
            var handler = new HttpClientHandler
            {
                UseProxy = proxy != null,
                Proxy = proxy?.ToWebProxy(),
                UseCookies = false,
                AllowAutoRedirect = allowAutoRedirect,
                MaxAutomaticRedirections = 5
            };

            return handler;
        }

        /// <summary>
        /// 健康探测单个代理：不污染流量计数，成功时复活被自动禁用的代理.
        /// </summary>
        /// <remarks>
        /// 与 <see cref="TestProxyAsync"/> 的区别是口径：探测是"我们主动去问它还活着吗"，
        /// 不是一次抓取。以前探测会把一次 GET 记成 SuccessCount++，成功率被自己的体检抬高，
        /// 自动禁用判据跟着失真。现在流量计数只由真实抓取写入。
        /// </remarks>
        /// <param name="proxy">要探测的代理（可以是已禁用的——复活就靠这个）.</param>
        /// <param name="testUrl">探测 URL.</param>
        /// <param name="timeoutSeconds">超时（秒），clamp 到 1~120.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>单个代理的探测结果.</returns>
        public async Task<ProxyProbeResult> ProbeAsync(
            ProxyServer proxy,
            string testUrl,
            int timeoutSeconds = 8,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(proxy);

            var wasDisabled = !proxy.IsEnabled;
            var timeout = Math.Clamp(timeoutSeconds, 1, 120);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var success = false;
            string? error = null;

            try
            {
                using var handler = this.CreateHttpClientHandler(proxy);
                using var client = new HttpClient(handler)
                {
                    Timeout = TimeSpan.FromSeconds(timeout),
                };
                client.DefaultRequestHeaders.Add("User-Agent", ProbeUserAgent);

                using var response = await client
                    .GetAsync(testUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                success = response.IsSuccessStatusCode;
                if (!success)
                {
                    error = $"HTTP {(int)response.StatusCode}";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // HttpClient.Timeout 抛的是 TaskCanceledException：报成"超时"比抛原始英文有用
                error = $"探测超时（{timeout}s）";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            watch.Stop();
            var latencyMs = watch.Elapsed.TotalMilliseconds;
            var revived = false;
            var required = this.ReviveRequirement(proxy);
            var streak = 0;

            lock (_lockObject)
            {
                proxy.RecordProbe(success, error);
                proxy.SetReviveRequirement(required);
                streak = proxy.ProbeSuccessStreak;

                if (success)
                {
                    proxy.RecordLatency(latencyMs);

                    // 迟滞：禁用之后必须"连续 required 轮"探测成功才回池。
                    // 单轮成功就复活会让抖动代理每分钟上线——日志刷满、成功率来回跳。
                    if (!proxy.IsEnabled && streak >= required)
                    {
                        proxy.Revive();
                        revived = true;
                    }
                }
            }

            if (revived)
            {
                _logger?.LogInformation(
                    "代理健康探测连续 {Streak} 轮成功，重新启用：{Proxy}",
                    streak,
                    proxy.Address);
            }
            else if (success && wasDisabled)
            {
                _logger?.LogInformation(
                    "代理探测成功但仍在观察期：{Proxy}，连续成功 {Streak}/{Required} 轮",
                    proxy.Address,
                    streak,
                    required);
            }
            else if (!success)
            {
                _logger?.LogDebug("代理健康探测失败：{Proxy}，{Error}", proxy.Address, error ?? "Unknown");
            }

            return new ProxyProbeResult
            {
                Address = proxy.Address,
                Success = success,
                LatencyMs = latencyMs,
                Error = error,
                WasDisabled = wasDisabled,
                Revived = revived,
                SuccessStreak = streak,
                RequiredSuccesses = required,
            };
        }

        /// <summary>
        /// 算这个代理这一轮复活需要连续成功几次：基础值 + 已复活次数，封顶 <see cref="MaxReviveSuccesses"/>.
        /// </summary>
        /// <remarks>
        /// 越复活越难复活，是给"反复上下线"的代理加的自然惩罚：一个每次都只能撑两分钟的代理，
        /// 第 4 次想回池要走 5 轮连续成功，期间如果又挂一次就重新计数——它最终会被留在池外，
        /// 而不是永远占着一个"看起来可用"的位置。
        /// </remarks>
        /// <param name="proxy">代理.</param>
        /// <returns>需要的连续成功轮数（>=1）.</returns>
        public int ReviveRequirement(ProxyServer proxy)
        {
            ArgumentNullException.ThrowIfNull(proxy);

            var baseline = Math.Clamp(this.ReviveAfterSuccesses, 1, MaxReviveSuccesses);
            return Math.Min(baseline + proxy.ReviveCount, MaxReviveSuccesses);
        }

        /// <summary>
        /// 巡检整个代理池（含已被自动禁用的），并发上限 8，避免一次体检把自己打成小规模压测.
        /// </summary>
        /// <param name="testUrl">探测 URL.</param>
        /// <param name="timeoutSeconds">单个代理超时（秒）.</param>
        /// <param name="cancellationToken">取消令牌.</param>
        /// <returns>本轮巡检报告.</returns>
        public async Task<ProxyHealthReport> HealthCheckAsync(
            string testUrl,
            int timeoutSeconds = 8,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(testUrl);

            var proxies = this.GetAllProxies();
            var startedAt = DateTime.UtcNow;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var results = new ProxyProbeResult[proxies.Count];

            using (var gate = new SemaphoreSlim(MaxProbeParallelism))
            {
                var tasks = proxies.Select(async (proxy, index) =>
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        results[index] = await this
                            .ProbeAsync(proxy, testUrl, timeoutSeconds, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            watch.Stop();
            var report = new ProxyHealthReport
            {
                StartedAt = startedAt,
                DurationMs = watch.Elapsed.TotalMilliseconds,
                TestUrl = testUrl,
                TimeoutSeconds = Math.Clamp(timeoutSeconds, 1, 120),
                Probes = results.Where(r => r != null).ToArray(),
            };

            _logger?.LogInformation(
                "代理健康巡检：{Working}/{Total} 可用，复活 {Revived} 个，仍不可用 {Down} 个，耗时 {Ms}ms",
                report.Working,
                report.Total,
                report.Revived,
                report.StillDisabled,
                (int)report.DurationMs);

            return report;
        }

        /// <summary>
        /// 探测用的 User-Agent（与抓取用同一族，免得"探测能过、抓取被拦"）.
        /// </summary>
        private const string ProbeUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        /// <summary>
        /// 一轮巡检的并发上限.
        /// </summary>
        public const int MaxProbeParallelism = 8;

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
    /// 一次代理池对齐的结果.
    /// </summary>
    public sealed class ProxyPoolSyncResult
    {
        /// <summary>
        /// Gets or sets 新增的代理数.
        /// </summary>
        public int Added { get; init; }

        /// <summary>
        /// Gets or sets 移除的代理数.
        /// </summary>
        public int Removed { get; init; }

        /// <summary>
        /// Gets or sets 原样保留（含全部计数）的代理数.
        /// </summary>
        public int Kept { get; init; }

        /// <summary>
        /// Gets or sets 对齐后的总数.
        /// </summary>
        public int Total { get; init; }
    }

    /// <summary>
    /// 单个代理的探测结果.
    /// </summary>
    public sealed class ProxyProbeResult
    {
        /// <summary>
        /// Gets or sets 代理地址（协议 + 主机 + 端口，不含凭据）.
        /// </summary>
        public string Address { get; init; } = string.Empty;

        /// <summary>
        /// Gets or sets a value indicating whether 本次探测是否成功.
        /// </summary>
        public bool Success { get; init; }

        /// <summary>
        /// Gets or sets 本次探测耗时（毫秒）.
        /// </summary>
        public double LatencyMs { get; init; }

        /// <summary>
        /// Gets or sets 失败原因；成功为 null.
        /// </summary>
        public string? Error { get; init; }

        /// <summary>
        /// Gets or sets a value indicating whether 探测前它是否已被禁用.
        /// </summary>
        public bool WasDisabled { get; init; }

        /// <summary>
        /// Gets or sets a value indicating whether 本次探测把它复活了.
        /// </summary>
        public bool Revived { get; init; }

        /// <summary>
        /// Gets or sets 本次探测之后它的连续成功轮数.
        /// </summary>
        public int SuccessStreak { get; init; }

        /// <summary>
        /// Gets or sets 本次探测时"回池需要连续成功几轮"（含复活次数递增）.
        /// </summary>
        public int RequiredSuccesses { get; init; }
    }

    /// <summary>
    /// 一轮代理巡检的报告.
    /// </summary>
    public sealed class ProxyHealthReport
    {
        /// <summary>
        /// Gets or sets 开始时间（UTC）.
        /// </summary>
        public DateTime StartedAt { get; init; }

        /// <summary>
        /// Gets or sets 总耗时（毫秒）.
        /// </summary>
        public double DurationMs { get; init; }

        /// <summary>
        /// Gets or sets 本轮用的探测 URL.
        /// </summary>
        public string TestUrl { get; init; } = string.Empty;

        /// <summary>
        /// Gets or sets 单个代理的超时（秒）.
        /// </summary>
        public int TimeoutSeconds { get; init; }

        /// <summary>
        /// Gets or sets 每个代理的探测结果.
        /// </summary>
        public IReadOnlyList<ProxyProbeResult> Probes { get; init; } = [];

        /// <summary>
        /// Gets 参检代理数.
        /// </summary>
        public int Total => this.Probes.Count;

        /// <summary>
        /// Gets 探测成功的数量.
        /// </summary>
        public int Working => this.Probes.Count(p => p.Success);

        /// <summary>
        /// Gets 本轮复活的数量.
        /// </summary>
        public int Revived => this.Probes.Count(p => p.Revived);

        /// <summary>
        /// Gets 探测前已禁用、本轮仍不可用的数量（复活失败的那些）.
        /// </summary>
        public int StillDisabled => this.Probes.Count(p => p.WasDisabled && !p.Revived);

        /// <summary>
        /// Gets 已禁用、探测成功但还在观察期（连续成功未达门槛）的数量.
        /// </summary>
        public int PendingRevive => this.Probes.Count(p => p.WasDisabled && !p.Revived && p.Success);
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