// <copyright file="AIAssistedHelper.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>
namespace CrawlerFramework.CrawlerCore.AI;

using System;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerCore.Extractors;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

/// <summary>
/// AI辅助解析器实现类.
/// </summary>
public partial class AIAssistedHelper : IAIHelper, IDisposable
{
    /// <summary>
    /// 缓存过期时间（毫秒）.
    /// </summary>
    private const int CacheExpirationMs = 300000; // 5分钟

    /// <summary>
    /// DOM 缓存条目上限。DOM 比原始 HTML 大得多，不设上限时 RSS 会随抓取量线性上涨。
    /// </summary>
    private const int MaxCachedDocuments = 32;

    /// <summary>
    /// 提取结果缓存条目上限.
    /// </summary>
    private const int MaxCachedResults = 256;

    /// <summary>
    /// 主要内容选择器.
    /// </summary>
    private static readonly string[] MainContentSelectors = [
        "//main",
        "//article",
        "//div[contains(@class, 'main') or contains(@class, 'content') or contains(@class, 'article') or contains(@class, 'post')]",
        "//section[contains(@class, 'main') or contains(@class, 'content') or contains(@class, 'article') or contains(@class, 'post')]"
    ];

    /// <summary>
    /// 日志记录器实例.
    /// </summary>
    private readonly ILogger<AIAssistedHelper> logger;

    /// <summary>
    /// 是否可用.
    /// </summary>
    private readonly bool isAvailable = true;

    /// <summary>
    /// HTML文档缓存.
    /// </summary>
    private readonly ConcurrentDictionary<string, CacheItem<HtmlDocument>> htmlDocumentCache = new ();

    /// <summary>
    /// 提取结果缓存.
    /// </summary>
    private readonly ConcurrentDictionary<string, CacheItem<object>> extractionResultCache = new ();

    /// <summary>
    /// 是否已释放资源.
    /// </summary>
    private bool disposed;

    /// <summary>
    /// 是否已初始化.
    /// </summary>
    private bool isInitialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="AIAssistedHelper"/> class.
    /// 初始化 <see cref="AIAssistedHelper"/> 类的新实例.
    /// </summary>
    /// <param name="logger">日志记录器实例.</param>
    public AIAssistedHelper(ILogger<AIAssistedHelper> logger)
    {
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger), "日志记录器参数不能为空");
    }

    /// <summary>
    /// Finalizes an instance of the <see cref="AIAssistedHelper"/> class.
    /// 终结器，确保资源被释放.
    /// </summary>
    ~AIAssistedHelper()
    {
        Dispose(false);
    }

    /// <summary>
    /// 初始化AI辅助解析器.
    /// </summary>
    /// <returns>异步任务.</returns>
    public Task InitializeAsync()
    {
        if (!this.isInitialized)
        {
            this.isInitialized = true;
            this.logger.LogInformation("AIAssistedHelper initialized successfully");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 关闭AI辅助解析器.
    /// </summary>
    /// <returns>异步任务.</returns>
    public Task ShutdownAsync()
    {
        if (this.isInitialized)
        {
            this.isInitialized = false;
            this.logger.LogInformation("AIAssistedHelper shutdown successfully");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 从HTML内容中提取主要内容.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>主要内容文本.</returns>
    public async Task<string> ExtractMainContentAsync(string htmlContent, string url = "")
    {
        if (string.IsNullOrWhiteSpace(htmlContent))
        {
            this.logger.LogWarning("Empty HTML content provided for extraction. URL: {Url}", url);
            return string.Empty;
        }

        var document = this.GetOrCreateHtmlDocument(htmlContent, url);
        return await this.ExtractMainContentAsync(document, url).ConfigureAwait(false);
    }

    /// <summary>
    /// 直接从已解析的 DOM 提取主要内容.
    /// </summary>
    /// <param name="document">已解析的 HTML 文档.</param>
    /// <param name="url">网页URL（可选）.</param>
    /// <returns>主要内容文本.</returns>
    /// <remarks>
    /// 旧实现每次都把整棵 DOM 序列化成 HTML 再 LoadHtml 一遍，单页要多解析一次；
    /// 这里直接在原文档上按选择器取节点并遍历文本，不复制、不重解析。
    /// </remarks>
    public async Task<string> ExtractMainContentAsync(HtmlDocument document, string url = "")
    {
        if (document?.DocumentNode == null)
        {
            return string.Empty;
        }

        try
        {
            var text = await Task.Run(() => this.ExtractMainContentCore(document)).ConfigureAwait(false);
            this.logger.LogDebug("Extracted main content with length: {Length}. URL: {Url}", text.Length, url);
            return text;
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to extract main content from document. URL: {Url}", url);
            return string.Empty;
        }
    }

    /// <summary>
    /// 从HTML内容中提取内容根据提示.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="prompt">提取提示.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取的内容文本.</returns>
    public async Task<string> ExtractWithPromptAsync(string htmlContent, string prompt, string url = "")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(htmlContent))
            {
                this.logger.LogWarning("Empty HTML content provided for prompt extraction");
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(prompt))
            {
                this.logger.LogWarning("Empty prompt provided for extraction");
                return string.Empty;
            }

            this.logger.LogDebug("Extracting content with prompt: {Prompt}", prompt);

            // 根据提示类型执行不同的提取策略
            string extractedContent;
            if (prompt.Contains("标题", StringComparison.OrdinalIgnoreCase) ||
                prompt.Contains("title", StringComparison.OrdinalIgnoreCase))
            {
                // 使用Task.Run在后台线程执行CPU绑定操作
                extractedContent = await Task.Run(() =>
                {
                    var doc = this.GetOrCreateHtmlDocument(htmlContent, url);
                    var docCopy = new HtmlDocument();
                    docCopy.LoadHtml(doc.DocumentNode.OuterHtml);
                    RemoveUnnecessaryContent(docCopy);
                    return this.ExtractTitle(docCopy.DocumentNode.OuterHtml, url);
                });
            }
            else if (prompt.Contains("元数据", StringComparison.OrdinalIgnoreCase) ||
                     prompt.Contains("meta", StringComparison.OrdinalIgnoreCase))
            {
                // 使用Task.Run在后台线程执行CPU绑定操作
                extractedContent = await Task.Run(() =>
                {
                    var doc = this.GetOrCreateHtmlDocument(htmlContent, url);
                    var docCopy = new HtmlDocument();
                    docCopy.LoadHtml(doc.DocumentNode.OuterHtml);
                    RemoveUnnecessaryContent(docCopy);
                    return this.ExtractMetaInformation(docCopy.DocumentNode.OuterHtml, url);
                });
            }
            else if (prompt.Contains("链接", StringComparison.OrdinalIgnoreCase) ||
                     prompt.Contains("link", StringComparison.OrdinalIgnoreCase))
            {
                // 使用Task.Run在后台线程执行CPU绑定操作
                extractedContent = await Task.Run(() =>
                {
                    var doc = this.GetOrCreateHtmlDocument(htmlContent, url);
                    var docCopy = new HtmlDocument();
                    docCopy.LoadHtml(doc.DocumentNode.OuterHtml);
                    RemoveUnnecessaryContent(docCopy);
                    return this.ExtractLinks(docCopy.DocumentNode.OuterHtml, url);
                });
            }
            else if (prompt.Contains("结构", StringComparison.OrdinalIgnoreCase) ||
                     prompt.Contains("structure", StringComparison.OrdinalIgnoreCase))
            {
                // 结构分析已经是异步方法
                extractedContent = await this.AnalyzeStructureAsync(htmlContent, url);
            }
            else
            {
                // 默认提取主要内容
                extractedContent = await this.ExtractMainContentAsync(htmlContent, url);

                // 限制结果长度
                if (extractedContent.Length > 2000)
                {
                    extractedContent = string.Concat(extractedContent.AsSpan(0, 2000), "...[内容过长，已截断]");
                }
            }

            this.logger.LogDebug("Successfully extracted content with prompt, result length: {Length}", extractedContent.Length);
            return extractedContent;
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to extract content with prompt: {Prompt}", prompt);
            return string.Empty;
        }
    }

    /// <summary>
    /// 分析HTML结构.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>HTML结构分析报告.</returns>
    public async Task<string> AnalyzeStructureAsync(string htmlContent, string url = "")
    {
        if (string.IsNullOrWhiteSpace(htmlContent))
        {
            this.logger.LogWarning("Empty HTML content provided for structure analysis");
            return string.Empty;
        }

        var document = this.GetOrCreateHtmlDocument(htmlContent, url);
        return await this.AnalyzeStructureAsync(document, url).ConfigureAwait(false);
    }

    /// <summary>
    /// 直接从已解析的 DOM 分析网页结构.
    /// </summary>
    /// <param name="document">已解析的 HTML 文档.</param>
    /// <param name="url">网页URL（可选）.</param>
    /// <returns>结构分析报告.</returns>
    public async Task<string> AnalyzeStructureAsync(HtmlDocument document, string url = "")
    {
        if (document?.DocumentNode == null)
        {
            return string.Empty;
        }

        try
        {
            var report = await Task.Run(() => this.BuildStructureReport(document)).ConfigureAwait(false);
            this.logger.LogDebug("Successfully analyzed HTML structure. URL: {Url}", url);
            return report;
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to analyze HTML structure. URL: {Url}", url);
            return string.Empty;
        }
    }

    /// <summary>
    /// 检查AI服务是否可用.
    /// </summary>
    /// <returns>如果AI服务可用则为true，否则为false.</returns>
    public Task<bool> IsAvailableAsync()
    {
        // 模拟AI服务可用性检查
        var available = this.isAvailable && this.isInitialized;
        this.logger.LogDebug("AI service availability: {Available}", available);
        return Task.FromResult(available);
    }

    /// <summary>
    /// 移除HTML文档中不需要的内容（仅用于按提示提取的旧路径）.
    /// </summary>
    /// <param name="doc">HTML文档.</param>
    private static void RemoveUnnecessaryContent(HtmlDocument doc)
    {
        var nodesToRemove = doc.DocumentNode.SelectNodes("//script | //style | //iframe | //noscript | //svg");
        if (nodesToRemove != null)
        {
            foreach (var node in nodesToRemove)
            {
                node.Remove();
            }
        }
    }

    /// <summary>
    /// 在已解析的文档上提取主要内容（不复制、不重解析）.
    /// </summary>
    /// <param name="document">HTML 文档.</param>
    /// <returns>清理后的正文，必要时带上标题.</returns>
    private string ExtractMainContentCore(HtmlDocument document)
    {
        var root = document.DocumentNode;
        string mainContent = string.Empty;

        foreach (var selector in MainContentSelectors)
        {
            var node = root.SelectSingleNode(selector);
            if (node != null && !string.IsNullOrWhiteSpace(node.InnerText))
            {
                mainContent = HtmlTextCollector.Collect(node);
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(mainContent))
        {
            mainContent = HtmlTextCollector.Collect(root);
        }

        var cleanedText = CleanTextContent(mainContent);
        var title = ExtractTitleFromDocument(root);
        if (!string.IsNullOrWhiteSpace(title) && !cleanedText.StartsWith(title))
        {
            cleanedText = $"{title}\n\n{cleanedText}";
        }

        return cleanedText;
    }

    /// <summary>
    /// 用同一棵 DOM 生成结构报告，替代原先每个指标各自重解析一次的写法.
    /// </summary>
    /// <param name="document">HTML 文档.</param>
    /// <returns>结构分析报告.</returns>
    private string BuildStructureReport(HtmlDocument document)
    {
        var root = document.DocumentNode;
        var builder = new StringBuilder();
        builder.AppendLine("# HTML结构分析报告");
        builder.AppendLine();

        var title = ExtractTitleFromDocument(root);
        if (!string.IsNullOrWhiteSpace(title))
        {
            builder.AppendLine("## 页面标题");
            builder.AppendLine($"- {title}");
            builder.AppendLine();
        }

        var metaInfo = BuildMetaInformation(root);
        if (!string.IsNullOrWhiteSpace(metaInfo))
        {
            builder.AppendLine("## 元数据");
            builder.AppendLine(metaInfo);
            builder.AppendLine();
        }

        builder.AppendLine("## 内容结构");
        builder.AppendLine($"- 段落数量: {CountParagraphs(root)}");

        for (var level = 1; level <= 6; level++)
        {
            var name = $"h{level}";
            var count = root.Descendants(name).Count(n => !HtmlTextCollector.IsInsideSkippedTag(n));
            builder.AppendLine($"- H{level}标题: {count}个");
        }

        builder.AppendLine($"- 链接数量: {CountLinks(root)}");

        var summary = this.ExtractMainContentCore(document);
        if (!string.IsNullOrWhiteSpace(summary))
        {
            builder.AppendLine();
            builder.AppendLine("## 内容摘要");
            builder.AppendLine(summary.Length > 500 ? string.Concat(summary.AsSpan(0, 500), "...") : summary);
        }

        return builder.ToString();
    }

    /// <summary>
    /// 提取标题：优先 title，其次 h1.
    /// </summary>
    /// <param name="root">文档根节点.</param>
    /// <returns>标题文本.</returns>
    private static string ExtractTitleFromDocument(HtmlNode root)
    {
        var titleNode = root.SelectSingleNode("//title");
        if (titleNode != null && !string.IsNullOrWhiteSpace(titleNode.InnerText))
        {
            return titleNode.InnerText.Trim();
        }

        var h1Node = root.SelectSingleNode("//h1");
        return h1Node != null && !string.IsNullOrWhiteSpace(h1Node.InnerText)
            ? h1Node.InnerText.Trim()
            : string.Empty;
    }

    /// <summary>
    /// 提取描述、关键词、og:title.
    /// </summary>
    /// <param name="root">文档根节点.</param>
    /// <returns>多行元数据文本.</returns>
    private static string BuildMetaInformation(HtmlNode root)
    {
        var metaInfo = new StringBuilder();

        var descriptionNode = root.SelectSingleNode("//meta[@name='description' or @property='og:description']");
        if (descriptionNode != null)
        {
            var content = descriptionNode.GetAttributeValue("content", string.Empty);
            if (!string.IsNullOrWhiteSpace(content))
            {
                metaInfo.AppendLine($"- 描述: {content}");
            }
        }

        var keywordsNode = root.SelectSingleNode("//meta[@name='keywords']");
        if (keywordsNode != null)
        {
            var content = keywordsNode.GetAttributeValue("content", string.Empty);
            if (!string.IsNullOrWhiteSpace(content))
            {
                metaInfo.AppendLine($"- 关键词: {content}");
            }
        }

        var ogTitleNode = root.SelectSingleNode("//meta[@property='og:title']");
        if (ogTitleNode != null)
        {
            var content = ogTitleNode.GetAttributeValue("content", string.Empty);
            if (!string.IsNullOrWhiteSpace(content))
            {
                metaInfo.AppendLine($"- 标题: {content}");
            }
        }

        return metaInfo.ToString().Trim();
    }

    /// <summary>
    /// 统计有效段落数（与旧逻辑一致：正文长度大于 50）.
    /// </summary>
    /// <param name="root">文档根节点.</param>
    /// <returns>段落数量.</returns>
    private static int CountParagraphs(HtmlNode root)
    {
        return root.Descendants("p")
            .Count(p => !HtmlTextCollector.IsInsideSkippedTag(p) && p.InnerText.Trim().Length > 50);
    }

    /// <summary>
    /// 统计带 href 的链接数量.
    /// </summary>
    /// <param name="root">文档根节点.</param>
    /// <returns>链接数量.</returns>
    private static int CountLinks(HtmlNode root)
    {
        return root.Descendants("a")
            .Count(a => !string.IsNullOrWhiteSpace(a.GetAttributeValue("href", string.Empty)));
    }

    /// <summary>
    /// 生成缓存键.
    /// </summary>
    /// <param name="prefix">缓存键前缀.</param>
    /// <param name="content">内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>唯一的缓存键.</returns>
    private static string GenerateCacheKey(string prefix, string content, string url = "")
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = System.Security.Cryptography.MD5.HashData(bytes);
        var hashString = Convert.ToHexString(hash).ToLower();
        return string.IsNullOrEmpty(url) ? $"{prefix}:{hashString}" : $"{prefix}:{url}:{hashString}";
    }

    /// <summary>
    /// 清理文本内容，移除多余的换行符和空格.
    /// </summary>
    /// <param name="text">原始文本内容.</param>
    /// <returns>清理后的文本内容.</returns>
    private static string CleanTextContent(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // 单遍扫描替代「3 个正则 + Split + LINQ + Join」：68KB 页面原来要全文过三遍并产生多份中间串。
        // 语义保持一致：空白连段里只要含换行就断行，否则压成一个空格；空行丢弃，行首尾去空白。
        var builder = new StringBuilder(text.Length);
        var line = new StringBuilder(128);
        var pendingSpace = false;

        void FlushLine()
        {
            var trimmed = line.ToString().Trim();
            if (trimmed.Length > 0)
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(trimmed);
            }

            line.Clear();
            pendingSpace = false;
        }

        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (c is '\r' or '\n')
                {
                    FlushLine();
                }
                else
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace && line.Length > 0)
            {
                line.Append(' ');
            }

            pendingSpace = false;
            line.Append(c);
        }

        FlushLine();
        return builder.ToString();
    }

    /// <summary>
    /// 获取或创建HTML文档.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>HTML文档.</returns>
    private HtmlDocument GetOrCreateHtmlDocument(string htmlContent, string url = "")
    {
        // 首先尝试从缓存获取
        var cachedDoc = this.GetCachedHtmlDocument(htmlContent, url);
        if (cachedDoc != null)
        {
            return cachedDoc;
        }

        // 如果缓存中没有，创建新的HTML文档
        var doc = new HtmlDocument();
        doc.LoadHtml(htmlContent);

        // 存入缓存
        this.CacheHtmlDocument(htmlContent, doc, url);

        return doc;
    }

    /// <summary>
    /// 从缓存获取HTML文档.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>HTML文档或null.</returns>
    private HtmlDocument? GetCachedHtmlDocument(string htmlContent, string url = "")
    {
        var key = GenerateCacheKey("html_doc", htmlContent, url);
        if (this.htmlDocumentCache.TryGetValue(key, out var cacheItem))
        {
            if (cacheItem.IsExpired)
            {
                // 如果缓存过期，移除它
                this.htmlDocumentCache.TryRemove(key, out _);
                this.logger.LogDebug("HTML document cache expired, removed from cache");
                return null;
            }

            this.logger.LogDebug("Retrieved HTML document from cache");
            return cacheItem.Value;
        }

        return null;
    }

    /// <summary>
    /// 将HTML文档存入缓存.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="doc">HTML文档.</param>
    /// <param name="url">URL（可选）.</param>
    private void CacheHtmlDocument(string htmlContent, HtmlDocument doc, string url = "")
    {
        var key = GenerateCacheKey("html_doc", htmlContent, url);
        var cacheItem = new CacheItem<HtmlDocument>(doc, DateTime.UtcNow.AddMilliseconds(CacheExpirationMs));
        this.htmlDocumentCache.TryAdd(key, cacheItem);
        TrimCache(this.htmlDocumentCache, MaxCachedDocuments);
        this.logger.LogDebug("Cached HTML document");
    }

    /// <summary>
    /// 超出上限时先清过期项，再按写入时间淘汰最旧的条目.
    /// </summary>
    /// <typeparam name="T">缓存值类型.</typeparam>
    /// <param name="cache">目标缓存.</param>
    /// <param name="maxEntries">允许的最大条目数.</param>
    private static void TrimCache<T>(ConcurrentDictionary<string, CacheItem<T>> cache, int maxEntries)
    {
        if (cache.Count <= maxEntries)
        {
            return;
        }

        foreach (var key in cache.Where(pair => pair.Value.IsExpired).Select(pair => pair.Key).ToArray())
        {
            cache.TryRemove(key, out _);
        }

        var overflow = cache.Count - maxEntries;
        if (overflow <= 0)
        {
            return;
        }

        foreach (var key in cache.OrderBy(pair => pair.Value.CreatedAt).Select(pair => pair.Key).Take(overflow).ToArray())
        {
            cache.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 从缓存获取提取结果.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="type">提取类型.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取结果或null.</returns>
    private string? GetCachedExtractionResult(string htmlContent, string type, string url = "")
    {
        return GetCachedExtractionResult<string>(htmlContent, type, url);
    }

    /// <summary>
    /// 从缓存获取提取结果（泛型版本）.
    /// </summary>
    /// <typeparam name="T">结果类型.</typeparam>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="type">提取类型.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取结果或null.</returns>
    private T? GetCachedExtractionResult<T>(string htmlContent, string type, string url = "")
    {
        var key = GenerateCacheKey($"extraction_{type}", htmlContent, url);
        if (this.extractionResultCache.TryGetValue(key, out var cacheItem))
        {
            if (cacheItem.IsExpired)
            {
                // 如果缓存过期，移除它
                this.extractionResultCache.TryRemove(key, out _);
                this.logger.LogDebug("Extraction result cache expired, removed from cache for type: {Type}", type);
                return default;
            }

            try
            {
                // 统一进行JSON反序列化
                var jsonString = cacheItem.Value as string ?? string.Empty;
                var result = JsonSerializer.Deserialize<T>(jsonString);
                this.logger.LogDebug("Retrieved and deserialized extraction result from cache for type: {Type}", type);
                return result;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to deserialize cached extraction result for type: {Type}", type);
                return default;
            }
        }

        return default;
    }

    /// <summary>
    /// 将提取结果存入缓存.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="type">提取类型.</param>
    /// <param name="result">提取结果.</param>
    /// <param name="url">URL（可选）.</param>
    private void CacheExtractionResult(string htmlContent, string type, string result, string url = "")
    {
        CacheExtractionResult(htmlContent, type, (object)result, url);
    }

    /// <summary>
    /// 将提取结果存入缓存（泛型版本）.
    /// </summary>
    /// <typeparam name="T">结果类型.</typeparam>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="type">提取类型.</param>
    /// <param name="result">提取结果.</param>
    /// <param name="url">URL（可选）.</param>
    private void CacheExtractionResult<T>(string htmlContent, string type, T result, string url = "")
    {
        try
        {
            var key = GenerateCacheKey($"extraction_{type}", htmlContent, url);
            object cacheValue;

            // 统一序列化为JSON
            var jsonString = JsonSerializer.Serialize(result);
            cacheValue = jsonString;

            var cacheItem = new CacheItem<object>(cacheValue, DateTime.UtcNow.AddMilliseconds(CacheExpirationMs));
            this.extractionResultCache.TryAdd(key, cacheItem);
            TrimCache(this.extractionResultCache, MaxCachedResults);
            this.logger.LogDebug("Cached extraction result for type: {Type}", type);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Failed to cache extraction result for type: {Type}", type);
        }
    }

    /// <summary>
    /// 释放资源.
    /// </summary>
    /// <param name="disposing">表示是否释放托管资源.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!this.disposed)
        {
            if (disposing)
            {
                // 清理缓存
                this.htmlDocumentCache.Clear();
                this.extractionResultCache.Clear();
                this.logger.LogInformation("AIAssistedHelper resources disposed successfully");
            }

            this.disposed = true;
        }
    }

    /// <summary>
    /// 释放资源.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 提取HTML标题.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取到的标题文本.</returns>
    private string ExtractTitle(string htmlContent, string url = "")
    {
        // 尝试从缓存获取结果
        var cachedResult = this.GetCachedExtractionResult(htmlContent, "title", url);
        if (cachedResult != null)
        {
            return cachedResult;
        }

        // 获取或创建HTML文档
        var doc = this.GetOrCreateHtmlDocument(htmlContent, url);

        // 优先提取<title>标签内容
        var titleElement = doc.DocumentNode.SelectSingleNode("//title");
        if (titleElement != null && !string.IsNullOrWhiteSpace(titleElement.InnerText))
        {
            var title = titleElement.InnerText.Trim();
            this.CacheExtractionResult(htmlContent, "title", title, url);
            return title;
        }

        // 如果没有<title>标签，尝试提取<h1>标签内容
        var h1Element = doc.DocumentNode.SelectSingleNode("//h1");
        if (h1Element != null && !string.IsNullOrWhiteSpace(h1Element.InnerText))
        {
            var title = h1Element.InnerText.Trim();
            this.CacheExtractionResult(htmlContent, "title", title, url);
            return title;
        }

        this.CacheExtractionResult(htmlContent, "title", string.Empty, url);
        return string.Empty;
    }

    /// <summary>
    /// 提取HTML元数据信息.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取到的元数据信息文本.</returns>
    private string ExtractMetaInformation(string htmlContent, string url = "")
    {
        // 尝试从缓存获取结果
        var cachedResult = this.GetCachedExtractionResult(htmlContent, "meta_info", url);
        if (cachedResult != null)
        {
            return cachedResult;
        }

        // 获取或创建HTML文档
        var doc = this.GetOrCreateHtmlDocument(htmlContent, url);

        var metaInfo = new StringBuilder();

        // 提取描述元数据
        var descriptionNode = doc.DocumentNode.SelectSingleNode("//meta[@name='description' or @property='og:description']");
        if (descriptionNode != null)
        {
            var content = descriptionNode.GetAttributeValue("content", string.Empty);
            if (!string.IsNullOrWhiteSpace(content))
            {
                metaInfo.AppendLine($"- 描述: {content}");
            }
        }

        // 提取关键词元数据
        var keywordsNode = doc.DocumentNode.SelectSingleNode("//meta[@name='keywords']");
        if (keywordsNode != null)
        {
            var content = keywordsNode.GetAttributeValue("content", string.Empty);
            if (!string.IsNullOrWhiteSpace(content))
            {
                metaInfo.AppendLine($"- 关键词: {content}");
            }
        }

        // 提取标题元数据（Open Graph）
        var ogTitleNode = doc.DocumentNode.SelectSingleNode("//meta[@property='og:title']");
        if (ogTitleNode != null)
        {
            var content = ogTitleNode.GetAttributeValue("content", string.Empty);
            if (!string.IsNullOrWhiteSpace(content))
            {
                metaInfo.AppendLine($"- 标题: {content}");
            }
        }

        var result = metaInfo.ToString().Trim();
        this.CacheExtractionResult(htmlContent, "meta_info", result, url);
        return result;
    }

    /// <summary>
    /// 提取HTML段落.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取到的段落列表.</returns>
    private List<string> ExtractParagraphs(string htmlContent, string url = "")
    {
        // 尝试从缓存获取结果（泛型版本，自动处理JSON反序列化）
        var cachedResult = this.GetCachedExtractionResult<List<string>>(htmlContent, "paragraphs", url);
        if (cachedResult != null)
        {
            return cachedResult;
        }

        // 获取或创建HTML文档
        var doc = this.GetOrCreateHtmlDocument(htmlContent, url);

        // 提取所有段落标签
        var pNodes = doc.DocumentNode.SelectNodes("//p");
        if (pNodes == null)
        {
            return [];
        }

        var paragraphs = pNodes.Select(p => p.InnerText.Trim())
            .Where(p => p.Length > 50) // 过滤太短的段落
            .ToList();

        // 使用泛型缓存方法，自动处理JSON序列化
        this.CacheExtractionResult(htmlContent, "paragraphs", paragraphs, url);

        return paragraphs;
    }

    /// <summary>
    /// 提取HTML标题等级.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>标题等级统计字典，键为标题等级（H1-H6），值为出现次数.</returns>
    private Dictionary<string, int> ExtractHeadings(string htmlContent, string url = "")
    {
        // 尝试从缓存获取结果（泛型版本，自动处理JSON反序列化）
        var cachedResult = this.GetCachedExtractionResult<Dictionary<string, int>>(htmlContent, "headings", url);
        if (cachedResult != null)
        {
            return cachedResult;
        }

        // 获取或创建HTML文档
        var doc = this.GetOrCreateHtmlDocument(htmlContent, url);

        var headings = new Dictionary<string, int> { { "H1", 0 }, { "H2", 0 }, { "H3", 0 }, { "H4", 0 }, { "H5", 0 }, { "H6", 0 } };

        // 提取所有标题标签（h1-h6）
        for (int i = 1; i <= 6; i++)
        {
            var headingNodes = doc.DocumentNode.SelectNodes($"//h{i}");
            if (headingNodes != null)
            {
                headings[$"H{i}"] = headingNodes.Count;
            }
        }

        // 使用泛型缓存方法，自动处理JSON序列化
        this.CacheExtractionResult(htmlContent, "headings", headings, url);

        return headings;
    }

    /// <summary>
    /// 提取HTML链接数量.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取到的链接数量.</returns>
    private int ExtractLinksCount(string htmlContent, string url = "")
    {
        // 尝试从缓存获取结果（泛型版本，自动处理JSON反序列化）
        var cachedResult = this.GetCachedExtractionResult<int>(htmlContent, "links_count", url);
        if (cachedResult != default)
        {
            return cachedResult;
        }

        // 获取或创建HTML文档
        var doc = this.GetOrCreateHtmlDocument(htmlContent, url);

        var links = doc.DocumentNode.SelectNodes("//a[@href]");
        var result = links?.Count ?? 0;

        // 使用泛型缓存方法，自动处理JSON序列化
        this.CacheExtractionResult(htmlContent, "links_count", result, url);

        return result;
    }

    /// <summary>
    /// 提取HTML链接.
    /// </summary>
    /// <param name="htmlContent">HTML内容.</param>
    /// <param name="url">URL（可选）.</param>
    /// <returns>提取到的链接列表文本.</returns>
    private string ExtractLinks(string htmlContent, string url = "")
    {
        // 尝试从缓存获取结果
        var cachedResult = this.GetCachedExtractionResult(htmlContent, "links", url);
        if (cachedResult != null)
        {
            return cachedResult;
        }

        // 尝试从缓存获取HTML文档
        var doc = this.GetCachedHtmlDocument(htmlContent, url);
        if (doc == null)
        {
            doc = new HtmlDocument();
            doc.LoadHtml(htmlContent);
            this.CacheHtmlDocument(htmlContent, doc, url);
        }

        var links = doc.DocumentNode.SelectNodes("//a[@href]");
        if (links == null || links.Count == 0)
        {
            this.CacheExtractionResult(htmlContent, "links", string.Empty, url);
            return string.Empty;
        }

        var linksText = new StringBuilder();
        var processedUrls = new HashSet<string>(); // 用于去重

        foreach (var link in links)
        {
            var href = link.GetAttributeValue("href", string.Empty);
            var text = link.InnerText.Trim();

            if (string.IsNullOrWhiteSpace(href) || processedUrls.Contains(href))
            {
                continue;
            }

            processedUrls.Add(href);

            // 限制每个链接的文本长度
            if (text.Length > 50)
            {
                text = string.Concat(text.AsSpan(0, 50), "...");
            }

            linksText.AppendLine($"- [{text}]({href})");
        }

        var result = linksText.ToString().Trim();
        this.CacheExtractionResult(htmlContent, "links", result, url);

        return result;
    }

    /// <summary>
    /// 缓存项结构体，用于存储缓存值和过期时间.
    /// </summary>
    /// <typeparam name="T">缓存值的类型.</typeparam>
    /// <param name="value">缓存的值.</param>
    /// <param name="expirationTime">缓存项的过期时间.</param>
    private readonly struct CacheItem<T>(T value, DateTime expirationTime)
    {
        /// <summary>
        /// Gets 获取缓存的值.
        /// </summary>
        public T Value { get; } = value;

        /// <summary>
        /// Gets a value indicating whether 获取一个值，指示缓存项是否已过期.
        /// </summary>
        public bool IsExpired => DateTime.UtcNow > this.ExpirationTime;

        /// <summary>
        /// Gets 缓存写入时间，用于超限时淘汰最旧条目.
        /// </summary>
        public DateTime CreatedAt { get; } = DateTime.UtcNow;

        /// <summary>
        /// Gets 获取缓存项的过期时间.
        /// </summary>
        private DateTime ExpirationTime { get; } = expirationTime;
    }
}