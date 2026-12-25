// CrawlerEntity/Configuration/AdvancedCrawlConfiguration.cs
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace  CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 高级配置管理
/// </summary>
public class AdvancedCrawlConfiguration : CrawlConfiguration
{
    // 性能设置
    /// <summary>
    /// 内存限制（MB）
    /// </summary>
    public int MemoryLimitMB { get; set; } = 500;
    /// <summary>
    /// 最大队列大小
    /// </summary>
    public int MaxQueueSize { get; set; } = 10000;
    /// <summary>
    /// 是否在请求里声明 <c>Accept-Encoding</c>（默认 null = 沿用下载器当前值，出厂为开启）.
    /// </summary>
    /// <remarks>
    /// 可空是刻意的：<c>false</c> 有明确含义（发 <c>identity</c>，见原始字节的页面），
    /// 而"没写"不该被解释成"关掉压缩"—— 关掉会让每个页面都按未压缩传输，
    /// 带宽和耗时都变差，属于运维不会希望由一次 API 调用顺手做出的改变.
    /// </remarks>
    public bool? EnableCompression { get; set; }

    // 重试设置
    /// <summary>
    /// 重试策略
    /// </summary>
    public RetryPolicy RetryPolicy { get; set; } = new RetryPolicy();

    // 重定向策略
    /// <summary>
    /// 重定向策略（跨主机要不要跟、跳数上限）
    /// </summary>
    public RedirectPolicy RedirectPolicy { get; set; } = new RedirectPolicy();

    // 代理设置
    /// <summary>
    /// 代理设置
    /// </summary>
    public ProxySettings ProxySettings { get; set; } = new ProxySettings();

    // 缓存设置
    /// <summary>
    /// 缓存设置
    /// </summary>
    public CacheSettings CacheSettings { get; set; } = new CacheSettings();

    // 监控设置
    /// <summary>
    /// 监控设置
    /// </summary>
    public MonitoringSettings MonitoringSettings { get; set; } = new MonitoringSettings();

    // 高级爬取设置
    /// <summary>
    /// 每域名并发上限（同一域名最多同时打几个请求）
    /// </summary>
    /// <remarks>
    /// 这个字段以前**只存在于 appsettings 的 <c>Basic</c> 段**，请求体里写它会被
    /// System.Text.Json 直接丢掉（反序列化忽略未知成员），于是"在请求里把并发压到 1"
    /// 完全不生效、也没有任何提示。现在补进请求体，并由 <c>StartAsync</c> 下发到门控。
    /// 小于等于 0 表示沿用 appsettings 的现值（引擎侧只在 &gt;0 时才下发给门控 ——
    /// 门控把小于等于 0 当 1 处理，若把 0 也下发，就等于把 appsettings 配的值压成 1）。
    /// </remarks>
    public int PerDomainMaxConcurrency { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 是否允许浏览器兜底渲染.
    /// </summary>
    /// <remarks>
    /// <para>可空：<c>null</c>（默认）= 请求体没表态，沿用当前（appsettings 配的策略）；
    /// <c>false</c> = 本轮明确禁止渲染，判定为壳页的页面按 shell-only 记账、不再起浏览器；
    /// <c>true</c> = 允许渲染。</para>
    /// <para>改成可空是因为旧的 <c>bool</c> 默认 <c>false</c> 一旦接线就等于"默认关掉兜底"：
    /// 请求体不写这个字段的调用方会突然失去 SPA 渲染能力，而且日志里看不出是默认值干的。
    /// 与 <c>proxySettings.enabled</c> 同一个理由 —— 默认值不能替用户做降低能力的决定。</para>
    /// </remarks>
    public bool? EnableJavascript { get; set; }
    /// <summary>
    /// JavaScript等待选择器数组
    /// </summary>
    public string[] JavascriptWaitForSelectors { get; set; } = [];
    /// <summary>
    /// JavaScript超时时间（秒）
    /// </summary>
    public int JavascriptTimeoutSeconds { get; set; } = 30;
    /// <summary>
    /// 本轮是否保留原始字节（RawData / blobs）；null = 沿用下载器当前值（出厂 false）.
    /// </summary>
    /// <remarks>
    /// 以前这个属性没有被任何下载路径读取，真正的开关在 <c>DownloadsConfig.IncludeRawData</c>，
    /// 于是"这轮我想留着原始字节便于比对"写进请求体不生效。现在经
    /// <c>IDownloadPolicySink</c> 下发到下载器；可空是为了区分"没表态"与"明确不要".
    /// </remarks>
    public bool? IncludeRawData { get; set; }

    // 数据清洗设置
    /// <summary>
    /// 数据清洗设置
    /// </summary>
    public DataCleaningSettings DataCleaningSettings { get; set; } = new DataCleaningSettings();
    /// <summary>
    /// 是否在抓取成功后跑一遍反爬检测；null = 沿用 appsettings 的 <c>AntiBot:EnableDetection</c>.
    /// </summary>
    /// <remarks>
    /// 原来是非空 <c>bool</c> 默认 <c>false</c>：请求体不写这个字段，反序列化结果就是 <c>false</c>，
    /// 一旦接线就会把 appsettings 里配着 <c>true</c> 的部署静默关掉。改成可空之后，
    /// "没表态"与"明确关掉"才分得开。
    /// </remarks>
    public bool? EnableAntiBotDetection { get; set; }

    // 插件配置
    /// <summary>
    /// 插件目录路径
    /// </summary>
    public string? PluginsDirectory { get; set; }
}
/// <summary>
/// 重试策略
/// </summary>
public class RetryPolicy
{
    /// <summary>
    /// 最大重试次数；null = 请求体没表态，沿用下载器配置.
    /// </summary>
    /// <remarks>
    /// 可空且**不给初值**是刻意的：<c>System.Text.Json</c> 对缺失属性保留 C# 初值，
    /// 写了 <c>= 3</c> 就等于把"没写"变成"写 3"，一个把 appsettings 配成 5 次的部署
    /// 会被一次 <c>control/start</c> 静默改成 3 次。缺省时的 3 次由下载器兜底。
    /// </remarks>
    public int? MaxRetries { get; set; }
    /// <summary>
    /// 初始延迟时间（秒）；null = 没表态，沿用 appsettings，再没有才按错误类型取基数.
    /// </summary>
    /// <remarks>
    /// 可空且不给初值是同一套理由（见 <see cref="MaxRetries"/>）。这里的初值尤其容易骗人：
    /// 它写的是 1 秒，而下载器的实际退避基数按错误类型是 2/5/10/3 秒 ——
    /// 一个从来没人读过的数字摆在配置里，比空着更糟。
    /// </remarks>
    public TimeSpan? InitialDelay { get; set; }

    /// <summary>
    /// 退避乘数；null = 没表态，沿用实际实现的 1.5.
    /// </summary>
    /// <remarks>
    /// 初值写的 2.0 与实际实现的 1.5 不一致，正是"配置写着、行为不认"的标本。
    /// 接上之后不表态就仍是 1.5，只有显式写才改，升级不会让现有部署的退避悄悄变慢。
    /// </remarks>
    public double? BackoffMultiplier { get; set; }

    /// <summary>
    /// 最大延迟时间（秒）；null = 没表态，沿用实际实现的 60 秒封顶.
    /// </summary>
    /// <remarks>
    /// 初值写的 5 分钟比实际封顶（60 秒）大 5 倍，同样是没人读过的数字。
    /// </remarks>
    public TimeSpan? MaxDelay { get; set; }

    /// <summary>
    /// 可重试的HTTP状态码数组（白名单语义，支持 <c>5xx</c> 通配）；空数组 = 没表态.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 第 85 项接上了。这里有两点必须说清，否则改这一项会出「明明改了一行、行为却整片变」的事故：
    /// </para>
    /// <para>
    /// 一、<b>空数组不等于「都不重试」</b>。空（含 null）表示「没表态」，退回升级前的黑名单判据
    /// （<c>HttpStatusPolicy</c> 的 400/404/405/410/413/422 不重试、其余重试）。初值原本写的是
    /// <c>["5xx","429","408"]</c>，那是白名单语义，接上之后会让 401/403/451 从「重试」变成「不重试」——
    /// 一次升级悄悄削弱反爬重试能力，没人会发现。所以初值改成空数组，行为与升级前一致。
    /// </para>
    /// <para>
    /// 二、<b>写了就按白名单走</b>。显式写 <c>["5xx","429","408"]</c> 就是要「只有这三类才重试」，
    /// 此时 403、451 不再重试，与默认黑名单在这两个码上结论相反 —— 这是用户的选择，不是缺陷。
    /// 合法写法只有三位具体码（<c>"403"</c>）与段写法（<c>"5xx"</c>）；范围写法不支持，写错的那项跳过。
    /// </para>
    /// <para>
    /// 该配置<b>不</b>影响「要不要起浏览器重放」（<c>HeadlessRenderPolicy.ShouldRender</c> 仍按
    /// 确定性失败判）：白名单描述的是「重试」，浏览器重放是另一件事，混在一起会让「把 404 列进白名单」
    /// 顺带把 404 页面也送进浏览器渲染。
    /// </para>
    /// </remarks>
    public string[] RetryableStatusCodes { get; set; } = [];
}
/// <summary>
/// 重定向策略
/// </summary>
public class RedirectPolicy
{
    /// <summary>
    /// 跨主机跳转的态度：<c>follow</c>（默认，历史行为）/ <c>same-host</c> / <c>allow-list</c>；
    /// null = 没表态，按 <c>follow</c> 走.
    /// </summary>
    /// <remarks>
    /// 为什么用字符串：<c>allowedDomains</c> 只作用于"哪些 URL 能进队列"，管不到跳转链 ——
    /// 一个白名单站点 302 到站外，下载器照样把请求打过去，只留一条"重定向跨主机"日志。
    /// 要真限制就得在跳转循环里逐跳判，而这个决定不能默认打开：把 allowedDomains 套上来会
    /// 顺手打断"正文在 CDN 子域"这类正常站点。
    /// </remarks>
    public string? CrossHostRedirects { get; set; }

    /// <summary>
    /// 跨主机白名单（仅在 <see cref="CrossHostRedirects"/> = <c>allow-list</c> 时参与判定），
    /// 支持 <c>cdn.example.com</c> 与 <c>*.example.com</c>.
    /// </summary>
    /// <remarks>
    /// 写在配置里但策略不是 allow-list 时它不产生任何效果 —— 这正是审计表把它单列进
    /// <c>partiallyApplied</c> 的原因，免得整项记进 applied 让人误以为"填了就生效".
    /// </remarks>
    public string[] AllowedRedirectHosts { get; set; } = [];

    /// <summary>
    /// 单条链最多跟几跳；null = 没表态，用实际实现的 5.
    /// </summary>
    /// <remarks>
    /// 5 来源于 HttpClient 的 <c>MaxAutomaticRedirections</c> 默认值，下载器自己跟随之后
    /// 这个数就写死在代码里了，运维没有任何出口。小于 1 的写法按 1 处理：0 跳的意思
    /// 其实就是"别跟随"，那是 <c>followRedirects=false</c> 的活，混在两个开关里只会让人猜。
    /// </remarks>
    public int? MaxRedirects { get; set; }
}
/// <summary>
/// 代理设置
/// </summary>
public class ProxySettings
{
    /// <summary>
    /// 是否启用代理
    /// </summary>
    /// <remarks>
    /// 可空是刻意的：请求体只写 <c>seedUrls</c> 时这个字段的反序列化结果必须能和"明确写 false"区分开，
    /// 否则控制台的"只抓这几个种子"会把 appsettings 里配好的代理一起关掉（详见 <c>RunProxyOptions</c>）。
    /// </remarks>
    public bool? Enabled { get; set; }
    /// <summary>
    /// 代理URL数组
    /// </summary>
    public string[] ProxyUrls { get; set; } = [];
    /// <summary>
    /// 代理轮换策略
    /// </summary>
    public ProxyRotationStrategy RotationStrategy { get; set; } = ProxyRotationStrategy.RoundRobin;
    /// <summary>
    /// 代理测试间隔时间（分钟）
    /// </summary>
    public int ProxyTestIntervalMinutes { get; set; } = 30;
}
/// <summary>
/// 缓存设置
/// </summary>
public class CacheSettings
{
    /// <summary>
    /// 是否启用缓存
    /// </summary>
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// 缓存持续时间（小时）
    /// </summary>
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromHours(24);
    /// <summary>
    /// 最大缓存大小（MB）
    /// </summary>
    public int MaxCacheSizeMB { get; set; } = 100;
}
/// <summary>
/// 监控设置
/// </summary>
public class MonitoringSettings
{
    /// <summary>
    /// 是否启用指标监控
    /// </summary>
    public bool EnableMetrics { get; set; } = true;
    /// <summary>
    /// 是否启用跟踪监控
    /// </summary>
    public bool EnableTracing { get; set; } = false;
    /// <summary>
    /// 指标监控端点
    /// </summary>
    public string MetricsEndpoint { get; set; } = "/metrics";
    /// <summary>
    /// 指标监控间隔时间（秒）
    /// </summary>
    public int MetricsIntervalSeconds { get; set; } = 30;
}
/// <summary>
/// 数据清洗设置
/// </summary>
public class DataCleaningSettings
{
    /// <summary>
    /// 是否移除重复内容
    /// </summary>
    /// <remarks>
    /// 语义是"同一轮抓取里内容指纹相同的页只保留一份正文"：后面的页仍然入库（URL、状态码、标题、
    /// 指纹都在），只把正文与原始字节清空，并在 <c>ExtractedData.duplicateOf</c> 里记下首个 URL。
    /// 不删除记录，是为了让"这个地址确实抓到过、内容与谁相同"可回溯。
    /// </remarks>
    public bool RemoveDuplicateContent { get; set; } = true;

    /// <summary>
    /// 参与去重的最小正文字符数（默认 256）
    /// </summary>
    /// <remarks>
    /// 太短的页面（错误页、跳转页、只有几个词的模板页）天然容易撞指纹，
    /// 把它们判成重复会掩盖真实的抓取问题，所以低于这个长度一律不参与去重。
    /// </remarks>
    public int MinDuplicateChars { get; set; } = 256;
    /// <summary>
    /// 去重的比较范围：<c>global</c>（默认，跨站点共用一个指纹表）或 <c>host</c>（按站点分表）
    /// </summary>
    public string DedupScope { get; set; } = "global";
    /// <summary>
    /// 按站点的去重例外规则，按顺序匹配，第一条命中的生效
    /// </summary>
    public IReadOnlyList<DedupHostRule> DedupHostRules { get; set; } = Array.Empty<DedupHostRule>();
    /// <summary>
    /// 是否移除脚本和样式
    /// </summary>
    public bool RemoveScriptsAndStyles { get; set; } = true;
    /// <summary>
    /// 是否归一化文本
    /// </summary>
    public bool NormalizeText { get; set; } = true;
    /// <summary>
    /// 最小内容长度
    /// </summary>
    public int MinContentLength { get; set; } = 100;
}
/// <summary>
/// 单个站点的去重规则（运行级形态，空值表示继承全局）
/// </summary>
/// <param name="Host">站点名，支持 <c>example.com</c> 与 <c>*.example.com</c>.</param>
/// <param name="Enabled">是否参与去重；null 表示继承.</param>
/// <param name="MinDuplicateChars">最小正文字符数；null 表示继承.</param>
/// <param name="Scope">比较范围 global / host；null 表示继承.</param>
public sealed record DedupHostRule(string Host, bool? Enabled, int? MinDuplicateChars, string? Scope);
/// <summary>
/// 代理轮换策略
/// </summary>
/// <remarks>
/// 必须带宽松转换器：没有它，配置文件里写 <c>"roundRobin"</c> 会让整份配置反序列化失败，
/// 配置接口随即退回默认值（代理看着像没配）。详见 <see cref="LenientEnumJsonConverter{TEnum}"/>。
/// </remarks>
[JsonConverter(typeof(LenientEnumJsonConverter<ProxyRotationStrategy>))]
public enum ProxyRotationStrategy
{
    /// <summary>
    /// 循环轮换代理
    /// </summary>
    RoundRobin,
    /// <summary>
    /// 随机轮换代理
    /// </summary>
    Random,
    /// <summary>
    /// 根据延迟时间轮换代理
    /// </summary>
    ByLatency,
    /// <summary>
    /// 粘性代理，保持使用相同代理
    /// </summary>
    Sticky
}