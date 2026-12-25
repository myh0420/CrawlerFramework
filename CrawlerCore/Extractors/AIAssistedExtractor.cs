// <copyright file="AIAssistedExtractor.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Extractors;

using CrawlerEntity.Models;
using CrawlerInterFaces.Interfaces;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

/// <summary>
/// AI辅助内容提取器.
/// </summary>
public class AIAssistedExtractor : IContentExtractor, IPlugin
{
    /// <summary>
    /// AI辅助帮助器实例，用于执行AI辅助提取操作.
    /// </summary>
    private readonly IAIHelper aiHelper;

    /// <summary>
    /// 日志记录器实例，用于记录提取操作的日志.
    /// </summary>
    private readonly ILogger logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AIAssistedExtractor"/> class.
    /// 初始化 <see cref="AIAssistedExtractor"/> 类的新实例.
    /// </summary>
    /// <param name="aiHelper">AI辅助帮助器实例.</param>
    /// <param name="logger">日志记录器实例.</param>
    public AIAssistedExtractor(IAIHelper aiHelper, ILogger logger)
    {
        this.aiHelper = aiHelper;
        this.logger = logger;
    }

    /// <summary>
    /// Gets 提取器名称.
    /// </summary>
    public string Name => "ai-assistant";

    // IPlugin implementation

    /// <inheritdoc/>
    /// <summary>
    /// 获取插件名称.
    /// </summary>
    public string PluginName => "AIAssistedExtractor";

    /// <inheritdoc/>
    /// <summary>
    /// 获取插件版本.
    /// </summary>
    public string Version => "1.0.0";

    /// <inheritdoc/>
    /// <summary>
    /// 获取插件描述.
    /// </summary>
    public string Description => "AI辅助内容提取器插件，使用AI技术提取和分析网页内容";

    /// <inheritdoc/>
    /// <summary>
    /// 获取插件类型.
    /// </summary>
    public PluginType PluginType => PluginType.Extractor;

    /// <inheritdoc/>
    /// <summary>
    /// 获取插件作者.
    /// </summary>
    public string Author => "CrawlerFramework Team";

    /// <inheritdoc/>
    /// <summary>
    /// 获取插件入口点类型.
    /// </summary>
    public Type EntryPointType => typeof(AIAssistedExtractor);

    /// <inheritdoc/>
    /// <summary>
    /// 获取插件优先级.
    /// </summary>
    public int Priority => 5;

    // ICrawlerComponent implementation

    /// <inheritdoc/>
    /// <summary>
    /// 初始化组件.
    /// </summary>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc/>
    /// <summary>
    /// 关闭组件.
    /// </summary>
    public Task ShutdownAsync() => Task.CompletedTask;

    /// <summary>
    /// 异步提取AI辅助内容.
    /// </summary>
    /// <param name="htmlDocument">HTML文档.</param>
    /// <param name="downloadResult">下载结果.</param>
    /// <returns>提取结果.</returns>
    public async Task<ExtractionResult> ExtractAsync(HtmlDocument htmlDocument, DownloadResult downloadResult)
    {
        try
        {
            // 交给 AI 的页面标识用最终落地地址：原始地址是 /a、实际内容是 /b/ 时，
            // 拿 /a 当上下文会让模型按错误的站点结构解释正文。
            var url = downloadResult.EffectiveUrl;

            // 直接把已解析的 DOM 交给 AI 助手：不再把整页序列化成 HTML 再重新解析，
            // 单页可省掉 2~3 次完整 DOM 构建。
            var mainContent = await this.aiHelper.ExtractMainContentAsync(htmlDocument, url).ConfigureAwait(false);

            // 使用同一棵 DOM 分析结构
            var structure = await this.aiHelper.AnalyzeStructureAsync(htmlDocument, url).ConfigureAwait(false);

            var result = new ExtractionResult
            {
                Links = [],
                Data = new ()
                {
                    ["mainContent"] = mainContent,
                    ["structure"] = structure,
                    ["isAIAssisted"] = true,
                },
            };

            this.logger.LogDebug("AI-assisted extraction completed for {Url}", url);
            return result;
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "AI-assisted extraction failed for {Url}", downloadResult.EffectiveUrl);
            return new ExtractionResult();
        }
    }
}