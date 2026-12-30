// CrawlerCore/Extractors/SelectorExtractor.cs

namespace CrawlerFramework.CrawlerCore.Extractors;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

/// <summary>
/// 配置驱动的字段抽取器：按 XPath 或 CSS 选择器取字段，选择器失效时用元素指纹自愈.
/// </summary>
/// <remarks>
/// 对标 Scrapling 的 adaptive 定位：第一次成功后把节点的结构特征存下来，
/// 站点改版导致 XPath 取不到时，先试上次的绝对路径，再按结构相似度重找，
/// 命中后把新路径写回指纹，下一次就不用重新匹配。
/// CSS 规则在入口处翻译成 XPath 并缓存，后续走同一条路径，指纹机制对两种写法一视同仁。
/// </remarks>
public sealed class SelectorExtractor : IContentExtractor, IPlugin
{
    /// <summary>
    /// 抽取结果里标记命中方式的后缀.
    /// </summary>
    public const string MatchSuffix = "__match";

    /// <summary>
    /// 自愈命中但文本形态不符时的命中方式标记.
    /// </summary>
    /// <remarks>
    /// 结构像、内容不像的节点不能当命中：记成 <c>suspect</c> 后
    /// 一不进命中率、二不产出字段值、三照样累加连续未命中（该触发改版告警）。
    /// </remarks>
    public const string SuspectMode = "suspect";

    /// <summary>
    /// 复用历史路径时要求的最低相似度.
    /// </summary>
    /// <remarks>
    /// 绝对路径会随 DOM 层级变化"漂移"到同层的另一个节点（实测多套一层 div 时，
    /// 旧路径命中的是外层容器），所以复用前必须再用指纹核一遍，比全量扫描的阈值更严.
    /// </remarks>
    private const double PathReuseMinScore = 0.7;

    /// <summary>
    /// CSS → XPath 的翻译缓存：同一条选择器每页都要用，别每页重解析一遍语法.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (string? XPath, string? Error)> CssTranslationCache =
        new(StringComparer.Ordinal);

    private readonly SelectorExtractionConfig config;

    private readonly ISelectorFingerprintStore store;

    private readonly ILogger logger;

    /// <summary>
    /// 命中率统计；未注册时为 null，此时只打日志不聚合.
    /// </summary>
    private readonly CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics? diagnostics;

    /// <summary>
    /// Initializes a new instance of the <see cref="SelectorExtractor"/> class.
    /// </summary>
    /// <param name="config">抽取配置.</param>
    /// <param name="store">指纹存储.</param>
    /// <param name="logger">日志记录器.</param>
    /// <param name="diagnostics">命中率统计（可空）.</param>
    public SelectorExtractor(
        SelectorExtractionConfig config,
        ISelectorFingerprintStore store,
        ILogger logger,
        CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics? diagnostics = null)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.diagnostics = diagnostics;
    }

    /// <inheritdoc/>
    public string Name => "SelectorExtractor";

    /// <inheritdoc/>
    public string PluginName => "SelectorExtractor";

    /// <inheritdoc/>
    public string Version => "1.0.0";

    /// <inheritdoc/>
    public string Description => "按 XPath 或 CSS 抽取字段，选择器失效时用元素指纹重定位";

    /// <inheritdoc/>
    public PluginType PluginType => PluginType.Extractor;

    /// <inheritdoc/>
    public string Author => "CrawlerFramework Team";

    /// <inheritdoc/>
    public Type EntryPointType => typeof(SelectorExtractor);

    /// <inheritdoc/>
    public int Priority => 6;

    /// <inheritdoc/>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc/>
    public Task ShutdownAsync() => Task.CompletedTask;

    /// <inheritdoc/>
    public async Task<ExtractionResult> ExtractAsync(HtmlDocument htmlDocument, DownloadResult downloadResult)
    {
        var result = new ExtractionResult();
        if (htmlDocument?.DocumentNode == null || this.config.Rules.Count == 0)
        {
            return result;
        }

        // 指纹按最终落地地址归属：跨主机 302 后页面属于目标主机，
        // 记到原始请求主机下会让自愈规则学到别人的结构。
        var host = ResolveHost(downloadResult?.EffectiveUrl);
        var url = downloadResult?.EffectiveUrl;
        foreach (var rule in this.config.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Name))
            {
                continue;
            }

            var useCss = !string.IsNullOrWhiteSpace(rule.Css);
            var xpath = rule.XPath;

            if (useCss)
            {
                if (!string.IsNullOrWhiteSpace(rule.XPath))
                {
                    this.logger.LogWarning(
                        "字段 {Rule} 同时配置了 xpath 与 css，按 css 执行：{Css}",
                        rule.Name,
                        rule.Css);
                }

                var (translated, error) = TranslateCss(rule.Css!);
                if (translated == null)
                {
                    // CSS 写错属于配置错，别让它伪装成"未命中"，否则会误导成站点改版
                    result.Data[$"{rule.Name}__error"] = error ?? "CSS 选择器无法翻译";
                    this.diagnostics?.Record(
                        host,
                        rule.Name,
                        CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitKind.Error,
                        url);
                    this.logger.LogWarning(
                        "字段 {Rule} 的 CSS 选择器无法翻译（{Host}）：{Css} → {Error}",
                        rule.Name,
                        host,
                        rule.Css,
                        error);
                    continue;
                }

                xpath = translated;
            }
            else if (string.IsNullOrWhiteSpace(xpath))
            {
                continue;
            }

            try
            {
                var nodes = SelectNodes(htmlDocument, xpath);
                var matchMode = nodes.Count > 0 ? "exact" : "miss";
                var suspectReason = string.Empty;

                if (nodes.Count == 0 && this.config.Adaptive)
                {
                    (nodes, matchMode, suspectReason) = await this.RelocateAsync(htmlDocument, host, rule).ConfigureAwait(false);
                }

                result.Data[$"{rule.Name}{MatchSuffix}"] = matchMode;
                this.RecordHit(host, rule.Name, matchMode, url);

                if (matchMode == SuspectMode)
                {
                    // 自愈捞到结构相似、内容不像的节点：宁可当没取到，也不产出错数据。
                    // 这里不写 result.Data[rule.Name]，下游就不会把旁边节点的文本当成价格存下来
                    this.logger.LogWarning(
                        "字段 {Rule} 在 {Host} 的自愈命中不可信（{Reason}），按未命中处理",
                        rule.Name,
                        host,
                        suspectReason);
                    continue;
                }

                if (nodes.Count == 0)
                {
                    this.logger.LogInformation(
                        "字段 {Rule} 在 {Host} 未定位到元素（选择器失效且未自愈）：{XPath}",
                        rule.Name,
                        host,
                        xpath);
                    continue;
                }

                result.Data[rule.Name] = rule.Multiple
                    ? nodes.Take(50).Select(node => ReadValue(node, rule)).Where(value => value.Length > 0).ToList()
                    : ReadValue(nodes[0], rule);

                // 只有"真取到值"才更新指纹，避免把空节点当成新的学习样本
                await this.RememberAsync(host, rule.Name, nodes[0], matchMode).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 单条规则失败不影响其他字段
                result.Data[$"{rule.Name}__error"] = ex.Message;
                this.diagnostics?.Record(
                    host,
                    rule.Name,
                    CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitKind.Error,
                    url);
                this.logger.LogWarning(ex, "字段 {Rule} 抽取失败：{Host}", rule.Name, host);
            }
        }

        return result;
    }

    private static string ReadValue(HtmlNode node, SelectorFieldRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.Attribute))
        {
            return node.GetAttributeValue(rule.Attribute, string.Empty)?.Trim() ?? string.Empty;
        }

        return ElementFingerprintMatcher.NormalizeText(node.InnerText, 4000);
    }

    private static List<HtmlNode> SelectNodes(HtmlDocument document, string xpath)
    {
        var nodes = document.DocumentNode.SelectNodes(xpath);
        if (nodes == null)
        {
            return [];
        }

        return nodes.Where(node => node.NodeType == HtmlNodeType.Element).ToList();
    }

    /// <summary>
    /// 把 CSS 选择器翻译成 XPath（带进程内缓存）.
    /// </summary>
    /// <param name="css">CSS 选择器.</param>
    /// <returns>成功的 XPath，或失败原因.</returns>
    private static (string? XPath, string? Error) TranslateCss(string css)
    {
        // 配置热改会把缓存顶大；上限只是护栏，清了重算成本很低
        if (CssTranslationCache.Count > 512)
        {
            CssTranslationCache.Clear();
        }

        return CssTranslationCache.GetOrAdd(
            css,
            key => CssSelectorTranslator.TryTranslate(key, out var translated, out var error)
                ? (translated, null)
                : (null, error));
    }

    private static string ResolveHost(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return uri.Host.ToLowerInvariant();
        }

        return string.Empty;
    }

    private async Task<(List<HtmlNode> Nodes, string Mode, string Reason)> RelocateAsync(HtmlDocument document, string host, SelectorFieldRule rule)
    {
        var fingerprint = await this.store.GetAsync(host, rule.Name).ConfigureAwait(false);

        // 第一优先：上次成功的绝对路径。站点只是换了 class，路径通常还成立，成本最低
        if (fingerprint != null && !string.IsNullOrWhiteSpace(fingerprint.LastGoodXPath))
        {
            var cached = SelectNodes(document, fingerprint.LastGoodXPath);
            if (cached.Count > 0 && fingerprint.Tag.Length > 0)
            {
                var cachedScore = ElementFingerprintMatcher.Score(fingerprint, cached[0]);
                if (cachedScore >= Math.Max(this.config.MinScore, PathReuseMinScore))
                {
                    // 路径还在、结构也对，但文本完全不像时不能硬认：
                    // 站点把价格节点删了、同层留了个"价格区"说明文字，路径照样能取到东西
                    if (this.IsRescuePlausible(fingerprint, cached[0], host, rule, out var cachedReason))
                    {
                        this.logger.LogInformation(
                            "字段 {Rule} 沿用上次定位路径（{Host}，相似度 {Score:F2}）：{XPath}",
                            rule.Name,
                            host,
                            cachedScore,
                            fingerprint.LastGoodXPath);
                        return (cached, "lastGood", string.Empty);
                    }

                    return ([], SuspectMode, cachedReason);
                }

                // 路径还能取到节点但明显不是同一个元素，交给相似度重找
                this.logger.LogDebug(
                    "字段 {Rule} 的历史路径漂移到其他节点（相似度 {Score:F2}），改为结构匹配",
                    rule.Name,
                    cachedScore);
            }
        }

        if (fingerprint == null)
        {
            return ([], "miss", string.Empty);
        }

        // 第二优先：结构相似度重找
        HtmlNode? best = null;
        var bestScore = 0d;
        foreach (var candidate in document.DocumentNode.Descendants())
        {
            if (candidate.NodeType != HtmlNodeType.Element ||
                !string.Equals(candidate.Name, fingerprint.Tag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var score = ElementFingerprintMatcher.Score(fingerprint, candidate);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        if (best != null && bestScore >= this.config.MinScore)
        {
            if (this.IsRescuePlausible(fingerprint, best, host, rule, out var adaptiveReason))
            {
                this.logger.LogInformation(
                    "字段 {Rule} 自适应重定位命中（{Host}，相似度 {Score:F2}）：{XPath}",
                    rule.Name,
                    host,
                    bestScore,
                    best.XPath);
                return ([best], "adaptive", string.Empty);
            }

            return ([], SuspectMode, adaptiveReason);
        }

        this.logger.LogWarning(
            "字段 {Rule} 在 {Host} 自适应未能命中（最高相似度 {Score:F2}，阈值 {Threshold:F2}）",
            rule.Name,
            host,
            bestScore,
            this.config.MinScore);
        return ([], "miss", string.Empty);
    }

    /// <summary>
    /// 自愈命中是否可信：关了校验或历史指纹没有文本时直接放行.
    /// </summary>
    /// <param name="fingerprint">历史指纹.</param>
    /// <param name="node">候选节点.</param>
    /// <param name="host">域名（日志用）.</param>
    /// <param name="rule">规则名（日志用）.</param>
    /// <param name="reason">不可信原因.</param>
    /// <returns>true 表示可信.</returns>
    private bool IsRescuePlausible(SelectorFingerprint fingerprint, HtmlNode node, string host, SelectorFieldRule rule, out string reason)
    {
        reason = string.Empty;
        if (!this.config.ValidateRescuedText)
        {
            return true;
        }

        if (ElementFingerprintMatcher.IsTextPlausible(fingerprint, node, out var textReason))
        {
            return true;
        }

        reason = textReason;
        this.logger.LogDebug(
            "字段 {Rule} 在 {Host} 的自愈候选文本形态不符：{Reason}",
            rule.Name,
            host,
            textReason);
        return false;
    }

    /// <summary>
    /// 记一笔命中方式；统计未注册时静默跳过.
    /// </summary>
    /// <param name="host">域名.</param>
    /// <param name="rule">字段名.</param>
    /// <param name="matchMode">命中方式（exact / lastGood / adaptive / miss）.</param>
    /// <param name="url">页面地址.</param>
    private void RecordHit(string host, string rule, string matchMode, string? url)
    {
        if (this.diagnostics == null)
        {
            return;
        }

        var kind = matchMode switch
        {
            "exact" => CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitKind.Exact,
            "lastGood" => CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitKind.LastGood,
            "adaptive" => CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitKind.Adaptive,
            SuspectMode => CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitKind.Suspect,
            _ => CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitKind.Miss,
        };

        this.diagnostics.Record(host, rule, kind, url);
    }

    private async Task RememberAsync(string host, string rule, HtmlNode node, string matchMode)
    {
        var existing = await this.store.GetAsync(host, rule).ConfigureAwait(false);
        var fingerprint = ElementFingerprintMatcher.Create(node, host, rule);

        if (existing != null)
        {
            fingerprint.Hits = existing.Hits + 1;
            fingerprint.AdaptiveHits = existing.AdaptiveHits + (matchMode == "adaptive" ? 1 : 0);
        }
        else
        {
            fingerprint.Hits = 1;
            fingerprint.AdaptiveHits = matchMode == "adaptive" ? 1 : 0;
        }

        await this.store.SaveAsync(fingerprint).ConfigureAwait(false);
    }
}