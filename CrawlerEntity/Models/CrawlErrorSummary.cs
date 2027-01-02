// CrawlerEntity/Models/CrawlErrorSummary.cs
namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 某一类错误的计数。
/// </summary>
/// <param name="ErrorType">错误类型：Network/AntiBot/Timeout/Http/Parse/Unknown。</param>
/// <param name="Count">数量。</param>
public sealed record CrawlErrorBucket(string ErrorType, int Count);

/// <summary>
/// 错误汇总：总量、错误量、按类型分布。
/// </summary>
public sealed class CrawlErrorSummary
{
    /// <summary>Gets 处理过的 URL 总数.</summary>
    public long TotalProcessed { get; init; }

    /// <summary>Gets 失败总数.</summary>
    public long TotalErrors { get; init; }

    /// <summary>Gets 按错误类型的分布（只含非零项，按数量降序）.</summary>
    public IReadOnlyList<CrawlErrorBucket> Distribution { get; init; } = [];

    /// <summary>Gets 错误率（百分比）.</summary>
    public double ErrorRate => this.TotalProcessed > 0 ? (double)this.TotalErrors / this.TotalProcessed * 100d : 0d;

    /// <summary>
    /// 由“错误类型 → 数量”的字典构造汇总，自动过滤零项并按数量降序.
    /// </summary>
    /// <param name="totalProcessed">处理总数.</param>
    /// <param name="buckets">分类计数.</param>
    /// <returns>汇总.</returns>
    public static CrawlErrorSummary FromBuckets(long totalProcessed, IEnumerable<KeyValuePair<string, int>> buckets)
    {
        var distribution = buckets
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new CrawlErrorBucket(kv.Key, kv.Value))
            .ToList();

        return new CrawlErrorSummary
        {
            TotalProcessed = totalProcessed,
            TotalErrors = distribution.Sum(b => b.Count),
            Distribution = distribution,
        };
    }
}

/// <summary>
/// 错误分类：把状态码与错误文案映射成稳定的错误类型，供存储层聚合与监控页展示共用。
/// </summary>
public static class ErrorClassifier
{
    /// <summary>网络层失败（拿不到响应）。</summary>
    public const string Network = "Network";

    /// <summary>反爬拦截（403、JS 挑战等）。</summary>
    public const string AntiBot = "AntiBot";

    /// <summary>限流（429）：域名在限我们，和 403 不是一回事。</summary>
    public const string RateLimited = "RateLimited";

    /// <summary>超时合计口径（历史数据与分不清阶段的旧记录）。</summary>
    public const string Timeout = "Timeout";

    /// <summary>等响应头超时：请求发出去了，服务端迟迟不给响应头。</summary>
    public const string TimeoutHeader = "TimeoutHeader";

    /// <summary>读正文超时：响应头到了、正文发一半卡住（空闲超时）。</summary>
    public const string TimeoutBody = "TimeoutBody";

    /// <summary>域名解析失败：本地 DNS 查不到这个名字，重试多少遍都一样。</summary>
    public const string DnsError = "DnsError";

    /// <summary>连接建立失败：端口没开、被拒、被重置。</summary>
    public const string ConnectError = "ConnectError";

    /// <summary>TLS 握手失败：证书过期/域名不符、协议版本对不上。</summary>
    public const string TlsError = "TlsError";

    /// <summary>
    /// 熔断跳过：本地熔断已开，这个 URL **一次请求都没发出去**.
    /// </summary>
    /// <remarks>
    /// 它必须和 <see cref="Network"/> 分开。以前熔断跳过记成 Network，站点那边一次都没收到请求，
    /// 面板上却写着"网络错误"—— 于是一堆人去查网络、查代理、查 DNS，真正该看的是"哪个域名刚才把熔断打穿了"。
    /// 第 147 项真实数据态实测：一次抓取里 7 条死信有 5 条是这种，全部堆在"其它网络错误"里。
    /// </remarks>
    public const string CircuitOpen = "CircuitOpen";

    /// <summary>
    /// 分类。
    /// </summary>
    /// <param name="statusCode">HTTP 状态码，0 表示没拿到响应.</param>
    /// <param name="errorMessage">错误信息（可空）.</param>
    /// <returns>错误类型.</returns>
    /// <remarks>
    /// 429 单独归 <see cref="RateLimited"/>：它和 403 的处置完全相反 —— 403 要换 UA/代理，
    /// 429 是"你太快了、等着"，混在一个桶里会让人照着反爬去调参数，越调越坏。
    /// </remarks>
    public static string Classify(int statusCode, string? errorMessage) =>
        Classify(statusCode, errorMessage, errorType: null);

    /// <summary>
    /// 判断这个类型名是否只是"看状态码"的占位（<c>HttpStatus</c>）.
    /// </summary>
    /// <param name="errorType">错误类型名.</param>
    /// <returns>是占位符时返回 true.</returns>
    /// <remarks>
    /// <c>ErrorType</c> 枚举里的 <c>HttpStatus</c> 只说明"这是 HTTP 状态类失败"，
    /// 具体是反爬、限流还是普通 4xx 得看状态码。把它当明确类型，账本会归 Unknown、
    /// 分布会归 AntiBot —— 同一件事三个名字。所以各处都按"没给类型"处理。
    /// </remarks>
    public static bool IsStatusCodePlaceholder(string? errorType) =>
        string.Equals(errorType, "HttpStatus", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 分类（带下载器给出的明确类型时优先采用）.
    /// </summary>
    /// <param name="statusCode">HTTP 状态码，0 表示没拿到响应.</param>
    /// <param name="errorMessage">错误信息（可空）.</param>
    /// <param name="errorType">下载器给出的明确错误类型（可空）.</param>
    /// <returns>错误类型.</returns>
    /// <remarks>
    /// 以前落库只按状态码归类，于是 429 被算成 <c>AntiBot</c>、<c>TimeoutHeader</c> 与
    /// <c>TimeoutBody</c> 被算成同一个 <c>Timeout</c> —— 下载器明明已经给了
    /// <c>ErrorType=RateLimited</c>，存进去却变了味。现在明确类型优先，
    /// 只有在类型为空或不在 <see cref="AllTypes"/> 里才回落到状态码/文案推断。
    /// <para>
    /// <c>HttpStatus</c> 是 <c>ErrorType</c> 枚举的兜底名，按"没给类型"处理。
    /// </para>
    /// </remarks>
    public static string Classify(int statusCode, string? errorMessage, string? errorType)
    {
        if (!string.IsNullOrWhiteSpace(errorType) && !IsStatusCodePlaceholder(errorType))
        {
            foreach (var known in AllTypes)
            {
                if (string.Equals(known, errorType, StringComparison.OrdinalIgnoreCase))
                {
                    return known;
                }
            }
        }

        if (statusCode == 0)
        {
            // 没拿到响应也可能是超时：下载器对超时会给明确类型，但旧数据、
            // 以及另建结果对象的地方（IErrorHandlingService）只有中文文案。
            // 以前这里一律算 Network —— 超时被记成"网络错误"，于是没人去调 timeoutSeconds。
            if (!string.IsNullOrEmpty(errorMessage))
            {
                // 熔断跳过必须排在所有"拿不到响应"的判断之前：这条失败的真相是
                // "压根没发请求"，不是网络。放在后面就会被后面的规则抢走。
                if (IsCircuitOpenMessage(errorMessage))
                {
                    return CircuitOpen;
                }

                if (errorMessage.Contains("没有收到响应头", StringComparison.Ordinal))
                {
                    return TimeoutHeader;
                }

                if (errorMessage.Contains("读取响应体超过", StringComparison.Ordinal))
                {
                    return TimeoutBody;
                }

                if (errorMessage.Contains("请求超时", StringComparison.Ordinal))
                {
                    return Timeout;
                }

                // 这里以前一律 Network：DNS 查不到、端口没开、证书过期三种处置完全不同
                // （DNS/TLS 重试无意义，端口没开多半是站点挂了或代理没起），却挤在一个桶里，
                // 面板上"网络错误 120"看不出该去改哪里
                if (IsDnsMessage(errorMessage))
                {
                    return DnsError;
                }

                // TLS 必须排在连接失败之前：Windows 上握手被对端关掉时，
                // 外层是 "The SSL connection could not be established"、内层偏偏是
                // "远程主机强迫关闭了一个现有的连接" —— 先判连接就会把 TLS 问题记成端口问题
                if (IsTlsMessage(errorMessage))
                {
                    return TlsError;
                }

                if (IsConnectMessage(errorMessage))
                {
                    return ConnectError;
                }
            }

            return Network;
        }

        if (statusCode == 429)
        {
            return RateLimited;
        }

        if (statusCode == 403)
        {
            return AntiBot;
        }

        if (statusCode is 408 or 504)
        {
            return Timeout;
        }

        if (statusCode >= 400)
        {
            return "Http";
        }

        return string.IsNullOrEmpty(errorMessage) ? "Unknown" : "Parse";
    }

    /// <summary>重定向链被拒（跳数超限、跨主机降级、重定向环）。</summary>
    public const string Redirect = "Redirect";

    /// <summary>
    /// 文案是否是"被本地熔断拦下、没发请求".
    /// </summary>
    /// <param name="message">错误文案.</param>
    /// <returns>是熔断跳过时返回 true.</returns>
    /// <remarks>
    /// 这条文案由 <c>AdvancedDownloader</c> 的熔断预检给出（"域名熔断中，未发起请求"）。
    /// 认文案是为了兜住那些只带 message、不带类型的构造点 —— 但下载器那条路径现在
    /// 已经直接给 <see cref="CircuitOpen"/> 类型，这里的文案判断只是兜底。
    /// </remarks>
    public static bool IsCircuitOpenMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        return message.Contains("域名熔断中", StringComparison.Ordinal)
            || message.Contains("未发起请求", StringComparison.Ordinal)
            || message.Contains("circuit open", StringComparison.OrdinalIgnoreCase)
            || message.Contains("circuit breaker", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 文案是否是域名解析失败.
    /// </summary>
    /// <param name="message">错误文案.</param>
    /// <returns>是 DNS 失败时返回 true.</returns>
    /// <remarks>
    /// 中英文都要认：.NET 的 SocketException 在中文 Windows 上给"不知道这样的主机"，
    /// 容器里多半是 "No such host is known"，Linux 上还有 "Name or service not known"。
    /// </remarks>
    public static bool IsDnsMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        return message.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase)
            || message.Contains("nodename nor servname", StringComparison.OrdinalIgnoreCase)
            || message.Contains("不知道这样的主机", StringComparison.Ordinal)
            || message.Contains("远程名称无法解析", StringComparison.Ordinal)
            || message.Contains("域名解析失败", StringComparison.Ordinal);
    }

    /// <summary>
    /// 文案是否是连接建立失败（端口没开/被拒/被重置）.
    /// </summary>
    /// <param name="message">错误文案.</param>
    /// <returns>是连接失败时返回 true.</returns>
    public static bool IsConnectMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        return message.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Connection reset", StringComparison.OrdinalIgnoreCase)
            || message.Contains("aborted", StringComparison.OrdinalIgnoreCase)
            || message.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
            || message.Contains("由于目标计算机积极拒绝", StringComparison.Ordinal)
            || message.Contains("连接被拒绝", StringComparison.Ordinal)
            || message.Contains("中止了一个已建立的连接", StringComparison.Ordinal)
            || message.Contains("远程主机强迫关闭", StringComparison.Ordinal);
    }

    /// <summary>
    /// 文案是否是 TLS 握手/证书失败.
    /// </summary>
    /// <param name="message">错误文案.</param>
    /// <returns>是 TLS 失败时返回 true.</returns>
    /// <remarks>
    /// "SSL" 会命中 .NET 的 "The SSL connection could not be established"；
    /// 证书类错误单独列，避免只认 SSL 三个字母。
    /// </remarks>
    public static bool IsTlsMessage(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        return message.Contains("SSL", StringComparison.OrdinalIgnoreCase)
            || message.Contains("TLS", StringComparison.OrdinalIgnoreCase)
            || message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
            || message.Contains("证书", StringComparison.Ordinal)
            || message.Contains("AuthenticationException", StringComparison.Ordinal);
    }

    /// <summary>
    /// 所有可能的错误类型（用于分布表补零，保证前端图例稳定）.
    /// </summary>
    /// <remarks>
    /// ContentInsufficient 不是 HTTP 失败，而是“HTTP 成功但只拿到 JS 空壳页”；
    /// 放在这里是为了让它出现在分布图里，而不是被算成成功内容。
    /// RateLimited 是下载器对 429 给出的明确类型（AdvancedDownloader 里写死），
    /// 不放进来就会被归成 Unknown —— 429 在统计里显示“未知”等于没做可见化。
    /// TimeoutHeader / TimeoutBody 是超时的两个阶段（等响应头 / 读正文卡住）：
    /// 前者该调 timeoutSeconds 或降并发，后者说明服务端发一半撂挑子，处置不同。
    /// Redirect 是下载器拒绝跟随重定向链时给的明确类型：不放进白名单，
    /// 账本会把它归 Unknown —— "不许跟的跳转"看起来像"不知道哪来的错"。
    /// Storage 是存储阶段失败的类型名（磁盘/句柄/后端超时），同样必须能露出来。
    /// DnsError / ConnectError / TlsError 是从 Network 里拆出来的三种"拿不到响应"：
    /// 前两者是"根本没连上"、后者是"连上了但握不上手"，处置分别是查域名、查端口/服务、查证书。
    /// CircuitOpen 是第四种"拿不到响应"，但它和网络一点关系没有：本地熔断已开，请求没发出去。
    /// 不放进白名单，<c>RunFailureLedger.NormalizeType</c> 会把它归 Unknown ——
    /// 那等于把"自己掐掉的请求"记成"不知道哪来的错"。
    /// </remarks>
    public static readonly string[] AllTypes =
    [
        Network, AntiBot, RateLimited, Timeout, TimeoutHeader, TimeoutBody, Redirect,
        DnsError, ConnectError, TlsError, CircuitOpen,
        "Http", "Parse", "Unknown", "ContentInsufficient", "Storage",
    ];
}