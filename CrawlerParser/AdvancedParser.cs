// <copyright file="AdvancedParser.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerParser;

using System.Diagnostics;
using System.Text.RegularExpressions;
using CrawlerCore.Extractors;
using CrawlerCore.Metrics;
using CrawlerEntity.Models;
using CrawlerInterFaces.Interfaces;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;

/// <summary>
/// 高级解析器，支持多种内容提取器和AI辅助解析.
/// </summary>
public partial class AdvancedParser : IParser, IPlugin
{
    /// <summary>
    /// 提取器字典，键为提取器名称，值为提取器实例.
    /// </summary>
    private readonly Dictionary<string, IContentExtractor> extractors;

    /// <summary>
    /// 日志记录器.
    /// </summary>
    private readonly ILogger<AdvancedParser> logger;

    /// <summary>
    /// AI助手.
    /// </summary>
    private readonly IAIHelper? aiHelper;

    /// <summary>
    /// 指标服务.
    /// </summary>
    private readonly CrawlerMetrics? metrics;

    /// <summary>
    /// 字段抽取配置；未配置时为 null.
    /// </summary>
    private readonly CrawlerEntity.Configuration.SelectorExtractionConfig? selectorConfig;

    /// <summary>
    /// 字段抽取配置的变化源；非 null 时规则改了不用重启.
    /// </summary>
    private readonly Func<CrawlerEntity.Configuration.SelectorExtractionConfig?>? selectorConfigProvider;

    /// <summary>
    /// 重建选择器提取器时的互斥锁（并发解析下只有一个线程重建）.
    /// </summary>
    private readonly object selectorGate = new();

    /// <summary>
    /// 当前选择器提取器绑的是哪一份配置快照（靠引用比较判断要不要重建）.
    /// </summary>
    private volatile CrawlerEntity.Configuration.SelectorExtractionConfig? selectorSnapshotConfig;

    /// <summary>
    /// 当前选择器提取器；规则为空/未启用时为 null.
    /// </summary>
    private volatile SelectorExtractor? selectorExtractor;

    /// <summary>
    /// 元素指纹存储；未配置时为 null.
    /// </summary>
    private readonly ISelectorFingerprintStore? fingerprintStore;

    /// <summary>
    /// 选择器命中率统计；未注册时为 null.
    /// </summary>
    private readonly CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics? selectorDiagnostics;

    /// <summary>
    /// 正文最小长度阈值（<c>crawlerConfig:DataProcessing:minContentLength</c>）；&lt;=0 表示不判.
    /// </summary>
    private readonly int minContentLength;

    /// <summary>
    /// 薄正文按域名的诊断；未注册时为 null.
    /// </summary>
    private readonly CrawlerFramework.CrawlerEntity.Diagnostics.ThinContentDiagnostics? thinContentDiagnostics;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdvancedParser"/> class.
    /// 构造函数，初始化HTML文档对象、提取器字典和日志记录器、AI助手和指标服务.
    /// </summary>
    /// <param name="logger">日志记录器.</param>
    /// <param name="aiHelper">AI助手.</param>
    /// <param name="metrics">指标服务.</param>
    /// <param name="selectorConfig">字段抽取配置（为空则不启用）.</param>
    /// <param name="fingerprintStore">元素指纹存储.</param>
    /// <param name="selectorDiagnostics">选择器命中率统计.</param>
    /// <param name="minContentLength">正文最小长度阈值（&lt;=0 表示不判）.</param>
    /// <param name="thinContentDiagnostics">薄正文按域名诊断.</param>
    /// <param name="selectorConfigProvider">字段抽取配置的变化源；传了就支持保存后热生效.</param>
    public AdvancedParser(
        ILogger<AdvancedParser> logger,
        IAIHelper? aiHelper = null,
        CrawlerMetrics? metrics = null,
        CrawlerEntity.Configuration.SelectorExtractionConfig? selectorConfig = null,
        ISelectorFingerprintStore? fingerprintStore = null,
        CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics? selectorDiagnostics = null,
        int minContentLength = 0,
        CrawlerFramework.CrawlerEntity.Diagnostics.ThinContentDiagnostics? thinContentDiagnostics = null,
        Func<CrawlerEntity.Configuration.SelectorExtractionConfig?>? selectorConfigProvider = null)
    {
        this.extractors = [];
        this.logger = logger;
        this.aiHelper = aiHelper;
        this.metrics = metrics;
        this.selectorConfig = selectorConfig;
        this.selectorConfigProvider = selectorConfigProvider;
        this.fingerprintStore = fingerprintStore;
        this.selectorDiagnostics = selectorDiagnostics;
        this.minContentLength = minContentLength;
        this.thinContentDiagnostics = thinContentDiagnostics;

        this.InitializeDefaultExtractors();
    }

    // IPlugin接口实现

    /// <summary>
    /// Gets 插件名称.
    /// </summary>
    public string PluginName => "AdvancedParser";

    /// <summary>
    /// Gets 插件版本.
    /// </summary>
    public string Version => "1.0.0";

    /// <summary>
    /// Gets 插件描述.
    /// </summary>
    public string Description => "高级解析器插件，支持多种内容提取器和AI辅助解析";

    /// <summary>
    /// Gets 插件类型.
    /// </summary>
    public PluginType PluginType => PluginType.Parser;

    /// <summary>
    /// Gets 插件作者.
    /// </summary>
    public string Author => "CrawlerFramework Team";

    /// <summary>
    /// Gets 插件入口点类型.
    /// </summary>
    public Type EntryPointType => typeof(AdvancedParser);

    /// <summary>
    /// Gets 插件优先级（数值越大，优先级越高）.
    /// </summary>
    public int Priority => 10;

    /// <summary>
    /// 异步解析下载结果，提取链接、元数据和内容.
    /// </summary>
    /// <param name="downloadResult">下载结果，包含URL、内容类型和内容.</param>
    /// <returns>解析结果，包含提取的链接、元数据和内容.</returns>
    public async Task<ParseResult> ParseAsync(DownloadResult downloadResult)
    {
        var result = new ParseResult();
        var stopwatch = Stopwatch.StartNew();

        // 创建OpenTelemetry追踪
        var tracer = TracerProvider.Default.GetTracer("CrawlerParser");
        using var span = tracer.StartActiveSpan("ParseAsync", SpanKind.Internal);

        if (downloadResult != null)
        {
            span.SetAttribute("url", downloadResult.Url);
            span.SetAttribute("content_type", downloadResult.ContentType ?? "unknown");
            span.SetAttribute("request_id", downloadResult.RequestId ?? "unknown");
        }

        try
        {
            // 参数验证
            if (downloadResult == null)
            {
                this.logger.LogWarning("ParseAsync called with null downloadResult");
                span.SetAttribute("error", true);
                span.SetAttribute("error.message", "Null downloadResult");
                return result;
            }

            // 渲染阶段捕获的接口数据先挂上：SPA 页面即使 DOM 为空也能拿到结构化内容
            this.AttachApiResponses(result, downloadResult);

            // 空壳页单独打标：HTTP 200 + 有 HTML，但正文其实是加载中的壳子
            if (downloadResult.ContentQuality == CrawlerEntity.Enums.ContentQuality.ShellOnly)
            {
                result.ExtractedData["contentQuality"] = "shellOnly";
                this.logger.LogWarning(
                    "Content is shell-only (needs JS rendering, nothing captured): {Url}",
                    downloadResult.Url);
            }

            if (string.IsNullOrEmpty(downloadResult.Content))
            {
                this.logger.LogWarning("ParseAsync called with empty content for {Url}", downloadResult.Url);
                span.SetAttribute("error", true);
                span.SetAttribute("error.message", "Empty content");
                return result;
            }

            if (downloadResult.ContentType?.StartsWith("text/html") == true)
            {
                span.SetAttribute("parse.mode", "html");

                // 每次解析用独立文档实例：字段级共享会让并发解析互相覆盖，实测两个页面拿到了同一份正文
                var document = TryLoadHtml(downloadResult.Content, out var loadError);
                if (document == null)
                {
                    // HtmlAgilityPack 对个别畸形嵌套会抛 InvalidProgramException（实测词表类页面），
                    // 这里退化成纯文本提取，保住正文，而不是整页丢弃。
                    this.logger.LogWarning(
                        loadError,
                        "HTML DOM build failed for {Url}, falling back to plain-text extraction",
                        downloadResult.Url);
                    span.SetAttribute("parse.fallback", "plain-text");
                    result.Title = downloadResult.Url;
                    result.TextContent = ExtractPlainText(downloadResult.Content);
                    result.ExtractedData["raw"] = result.TextContent;
                    return result;
                }

                // 顺序执行提取器：它们都是同步的 CPU 操作，Task.WhenAll 只是多一层调度开销；
                // 而且 ContentExtractor 会移除 script/style 节点，和并行读取同一棵 DOM 存在竞态。
                foreach (var extractor in this.extractors.Values)
                {
                    var extractorResult = await extractor.ExtractAsync(document, downloadResult).ConfigureAwait(false);
                    result.Links.AddRange(extractorResult.Links);
                    foreach (var data in extractorResult.Data)
                    {
                        result.ExtractedData[data.Key] = data.Value;
                    }
                }

                // 提取标题和文本内容
                result.Title = ExtractTitle(document);
                result.TextContent = ExtractTextContent(document);
            }
            else if (downloadResult.ContentType?.StartsWith("text/") == true)
            {
                span.SetAttribute("parse.mode", "text");

                // 处理纯文本内容
                result.TextContent = downloadResult.Content;
                result.ExtractedData["raw"] = downloadResult.Content;

                // 简单提取纯文本的前100个字符作为标题
                result.Title = downloadResult.Content.Length > 100
                    ? string.Concat(downloadResult.Content.AsSpan(0, 100), "...")
                    : downloadResult.Content;
            }
            else if (downloadResult.ContentType?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                span.SetAttribute("parse.mode", "json");

                // 处理JSON内容
                try
                {
                    result.TextContent = downloadResult.Content;
                    result.ExtractedData["json"] = downloadResult.Content;
                    result.Title = "JSON Data";
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to parse JSON content for {Url}", downloadResult.Url);
                    span.SetAttribute("error", true);
                    span.SetAttribute("error.message", "JSON parsing failed");
                    span.SetAttribute("error.type", "JSONParseException");
                    result.TextContent = downloadResult.Content;
                    result.ExtractedData["raw"] = downloadResult.Content;
                }
            }
            else
            {
                span.SetAttribute("parse.mode", "raw");

                // 处理其他内容类型，作为原始数据保存
                result.ExtractedData["raw"] = downloadResult.Content;
                result.Title = $"{downloadResult.ContentType} Data";
            }

            this.RecordThinContent(downloadResult, result);

            result.IsSuccess = true;
            span.SetAttribute("success", true);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Parsing failed for {Url}", downloadResult?.Url);
            span.SetAttribute("error", true);
            span.SetAttribute("error.message", ex.Message);
            span.SetAttribute("error.type", ex.GetType().Name);
            span.RecordException(ex);
        }
        finally
        {
            stopwatch.Stop();
            result.ParseTimeMs = stopwatch.ElapsedMilliseconds;
            span.SetAttribute("duration_ms", stopwatch.Elapsed.TotalMilliseconds);

            // 记录解析时间指标
            if (downloadResult != null && this.metrics != null)
            {
                this.metrics.RecordParseDuration(downloadResult.Url, stopwatch.ElapsedMilliseconds);
            }
        }

        return result;
    }

    /// <summary>
    /// 记一次"正文比 minContentLength 还短"的观测（按域名聚合）.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 阈值以前只存在于配置和校验器里——能改、能回 200、**没有任何代码读它**，
    /// 所以"薄正文"这件事在系统里从来没有发生过。这里把它接上：解析出正文后给长度，
    /// 短于阈值就记一笔，<c>GET /api/Monitor/diagnostics/thin</c> 按域名回答"哪个站薄、薄到多少"。
    /// </para>
    /// <para>
    /// 只数非空白字符：满页缩进和换行的 HTML 能被"字符数"轻易撑过阈值，
    /// 那正是需要被这条判据抓住的页面。
    /// </para>
    /// <para>
    /// 不让它打 Warning：列表页、分页页天然就短，逐页告警只会把日志刷满。
    /// 观测入口是端点，不是日志。
    /// </para>
    /// </remarks>
    /// <param name="downloadResult">下载结果.</param>
    /// <param name="result">解析结果.</param>
    private void RecordThinContent(DownloadResult downloadResult, ParseResult result)
    {
        if (this.thinContentDiagnostics == null || this.minContentLength <= 0)
        {
            return;
        }

        if (result.TextContent == null)
        {
            // 没产出正文（二进制/未识别类型）不是"薄"，是不适用于这条判据
            return;
        }

        var contentChars = CountVisibleChars(result.TextContent);
        if (contentChars >= this.minContentLength)
        {
            return;
        }

        this.thinContentDiagnostics.Record(downloadResult.Url, contentChars, this.minContentLength);
        result.ExtractedData["thinContent"] = "true";
        result.ExtractedData["contentChars"] = contentChars;

        this.logger.LogDebug(
            "正文过薄：{Url} 正文 {Chars} 字符 < minContentLength {Threshold}",
            downloadResult.Url,
            contentChars,
            this.minContentLength);
    }

    /// <summary>
    /// 数正文里的非空白字符数（不分配新字符串）.
    /// </summary>
    /// <param name="text">正文.</param>
    /// <returns>非空白字符数.</returns>
    private static int CountVisibleChars(string text)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// 添加自定义提取器.
    /// </summary>
    /// <param name="name">提取器名称.</param>
    /// <param name="extractor">提取器实例.</param>
    public void AddExtractor(string name, IContentExtractor extractor)
    {
        this.extractors[name] = extractor;
    }

    /// <summary>
    /// 异步初始化解析器，当前实现为空.
    /// </summary>
    /// <returns>已完成任务.</returns>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>
    /// 异步关闭解析器，当前实现为空.
    /// </summary>
    /// <returns>已完成任务.</returns>
    public Task ShutdownAsync() => Task.CompletedTask;

    /// <summary>
    /// 提取HTML文档的文本内容，移除脚本和样式标签
    /// </summary>
    /// <returns>文本内容</returns>
    // 使用GeneratedRegexAttribute在编译时生成正则表达式
    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex WhitespaceRegex();

    /// <summary>
    /// 把无头渲染捕获的后台接口响应挂到解析结果里.
    /// </summary>
    /// <param name="result">解析结果.</param>
    /// <param name="downloadResult">下载结果.</param>
    private void AttachApiResponses(ParseResult result, DownloadResult downloadResult)
    {
        if (downloadResult.ApiResponses is not { Count: > 0 })
        {
            return;
        }

        var list = new List<Dictionary<string, object>>(downloadResult.ApiResponses.Count);
        foreach (var api in downloadResult.ApiResponses)
        {
            list.Add(new Dictionary<string, object>
            {
                ["url"] = api.Url,
                ["status"] = api.StatusCode,
                ["contentType"] = api.ContentType,
                ["originalLength"] = api.OriginalLength,
                ["truncated"] = api.IsTruncated,
                ["body"] = api.Body,
            });
        }

        result.ExtractedData["apiResponses"] = list;
        this.logger.LogDebug("Attached {Count} captured API responses for {Url}", list.Count, downloadResult.Url);
    }

    /// <summary>
    /// 初始化默认提取器，包括链接提取器、元数据提取器和内容提取器.
    /// </summary>
    private void InitializeDefaultExtractors()
    {
        this.AddExtractor("links", new LinkExtractor());
        this.AddExtractor("metadata", new MetadataExtractor());
        this.AddExtractor("content", new ContentExtractor());

        // 配置驱动的字段抽取：没配规则就不挂，省一次全量 DOM 遍历。
        // 有变化源时挂一层可刷新代理：规则改了重建内层提取器，"改完点保存即生效"对这一节也成立
        var selector = this.selectorConfigProvider != null
            ? CreateRefreshableSelectorExtractor(this.ResolveSelectorExtractor)
            : this.CreateSelectorExtractor(this.selectorConfig);

        if (selector != null)
        {
            this.AddExtractor("selector", selector);
        }

        // 如果AI助手可用，添加AI辅助提取器
        if (this.aiHelper != null)
        {
            this.AddExtractor("ai-assistant", new AIAssistedExtractor(this.aiHelper, this.logger));
        }
    }

    /// <summary>
    /// 按配置造一个选择器提取器；未启用、没有规则或缺指纹存储时返回 null（不挂提取器）.
    /// </summary>
    /// <param name="config">字段抽取配置.</param>
    /// <returns>提取器或 null.</returns>
    private SelectorExtractor? CreateSelectorExtractor(CrawlerEntity.Configuration.SelectorExtractionConfig? config)
        => config?.Enabled == true && config.Rules.Count > 0 && this.fingerprintStore != null
            ? new SelectorExtractor(config, this.fingerprintStore, this.logger, this.selectorDiagnostics)
            : null;

    /// <summary>
    /// 取当前该用的选择器提取器，规则换过就重建一次.
    /// </summary>
    /// <returns>提取器；不该挂时为 null.</returns>
    /// <remarks>
    /// 靠配置快照的引用比较判断"换过没有"：提供者在每次变更时造新对象，
    /// 所以这里不用逐条比规则，也不用每页扫一遍配置。
    /// </remarks>
    private IContentExtractor? ResolveSelectorExtractor()
    {
        var provider = this.selectorConfigProvider;
        if (provider == null)
        {
            return this.selectorExtractor;
        }

        var latest = provider();
        if (ReferenceEquals(latest, this.selectorSnapshotConfig))
        {
            return this.selectorExtractor;
        }

        lock (this.selectorGate)
        {
            // 并发解析时多个线程同时发现变化，只让第一个重建，其余直接复用
            if (ReferenceEquals(latest, this.selectorSnapshotConfig))
            {
                return this.selectorExtractor;
            }

            var rebuilt = this.CreateSelectorExtractor(latest);
            this.selectorExtractor = rebuilt;
            this.selectorSnapshotConfig = latest;

            if (rebuilt == null && latest?.Enabled == true && latest.Rules.Count > 0)
            {
                // 规则配好了却抽不出来，最常见的原因就是指纹存储没注册——一句话点明，别让人猜
                this.logger.LogWarning(
                    "Field selector rules are enabled ({Count} rule(s)) but no fingerprint store is registered; extraction stays off",
                    latest.Rules.Count);
            }
            else if (rebuilt != null)
            {
                this.logger.LogInformation(
                    "Field selector rules applied without restart: {Count} rule(s)",
                    latest!.Rules.Count);
            }

            return rebuilt;
        }
    }

    /// <summary>
    /// 造一个"可刷新的选择器提取器"代理.
    /// </summary>
    /// <param name="resolve">返回当前该用的内层提取器.</param>
    /// <returns>代理实例.</returns>
    private static IContentExtractor CreateRefreshableSelectorExtractor(Func<IContentExtractor?> resolve) =>
        new RefreshableSelectorExtractor(resolve);

    /// <summary>
    /// 可刷新的选择器提取器代理.
    /// </summary>
    /// <remarks>
    /// 不把 <see cref="SelectorExtractor"/> 从 <c>extractors</c> 字典里挪出来的原因是顺序：
    /// 字典按插入序遍历，selector 要站在 content 之后、ai-assistant 之前。
    /// 用一层代理就把"热更新"关在构造期，解析主流程一行都不用动。
    /// </remarks>
    private sealed class RefreshableSelectorExtractor : IContentExtractor
    {
        private readonly Func<IContentExtractor?> resolve;

        public RefreshableSelectorExtractor(Func<IContentExtractor?> resolve) => this.resolve = resolve;

        public string Name => "selector";

        public Task InitializeAsync() => Task.CompletedTask;

        public Task ShutdownAsync() => Task.CompletedTask;

        public async Task<ExtractionResult> ExtractAsync(HtmlDocument htmlDocument, DownloadResult downloadResult)
        {
            var inner = this.resolve();
            return inner == null
                ? new ExtractionResult()
                : await inner.ExtractAsync(htmlDocument, downloadResult).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 构建HTML DOM，失败时重试一次（关闭嵌套标签修正）。
    /// </summary>
    /// <param name="html">HTML源码.</param>
    /// <param name="error">失败时的异常.</param>
    /// <returns>构建成功的文档，失败时为 null.</returns>
    private HtmlDocument? TryLoadHtml(string html, out Exception? error)
    {
        error = null;

        try
        {
            var document = new HtmlDocument();
            document.LoadHtml(html);
            return document;
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "First HTML load attempt failed, retrying without nested-tag repair");
            error = ex;
        }

        try
        {
            var document = new HtmlDocument { OptionFixNestedTags = false };
            document.LoadHtml(html);
            error = null;
            return document;
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Second HTML load attempt failed");
            error = ex;
            return null;
        }
    }

    /// <summary>
    /// 从HTML源码中剥离标签、脚本与样式，得到纯文本.
    /// </summary>
    /// <param name="html">HTML源码.</param>
    /// <returns>纯文本.</returns>
    private static string ExtractPlainText(string html)
    {
        var withoutScripts = Regex.Replace(html, "<(script|style)[^>]*>.*?</\\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var withoutTags = Regex.Replace(withoutScripts, "<[^>]+>", " ");
        return HtmlEntity.DeEntitize(withoutTags).Trim();
    }

    /// <summary>
    /// 提取HTML文档的标题.
    /// </summary>
    /// <param name="document">HTML文档.</param>
    /// <returns>标题文本.</returns>
    private static string ExtractTitle(HtmlDocument document)
    {
        return document.DocumentNode
            .SelectSingleNode("//title")?
            .InnerText?
            .Trim() ?? string.Empty;
    }

    /// <summary>
    /// 提取HTML文档的文本内容，移除脚本和样式标签.
    /// </summary>
    /// <param name="document">HTML文档.</param>
    /// <returns>文本内容.</returns>
    private static string ExtractTextContent(HtmlDocument document)
    {
        // 直接在原文档上收集正文：跳过 script/style，不再 OuterHtml + LoadHtml 复制整棵树。
        // 原来的写法等于每页多解析一次 DOM，实测是解析阶段最大的一笔重复开销。
        var root = document.DocumentNode.SelectSingleNode("//body") ?? document.DocumentNode;
        var text = HtmlTextCollector.Collect(root);

        // 使用编译时生成的正则表达式替换多个连续空白字符为单个空格
        return WhitespaceRegex().Replace(text, " ").Trim();
    }
}