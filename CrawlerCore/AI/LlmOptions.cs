// <copyright file="LlmOptions.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>
namespace CrawlerFramework.CrawlerCore.AI;

using System;

/// <summary>
/// 大模型抽取配置。对应 appsettings 的 crawlerConfig:AI 节。
/// </summary>
public sealed class LlmOptions
{
    /// <summary>
    /// 配置节名称（相对 crawlerConfig）。
    /// </summary>
    public const string SectionName = "AI";

    /// <summary>
    /// Gets or sets a value indicating whether 是否启用大模型抽取。
    /// 关闭时 IAIHelper 仍是本地规则实现，行为与之前完全一致。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets OpenAI 兼容网关地址，例如 https://api.deepseek.com/v1 或本地 vLLM 的 http://127.0.0.1:8000/v1。
    /// 已是完整 /chat/completions 地址时按原样使用。
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 模型名，例如 deepseek-chat、qwen2.5-72b-instruct。
    /// </summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets API 密钥。留空时读 <see cref="ApiKeyEnvironmentVariable"/>，避免把密钥写进配置文件。
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 存放 API 密钥的环境变量名。
    /// </summary>
    public string ApiKeyEnvironmentVariable { get; set; } = "CRAWLER_LLM_API_KEY";

    /// <summary>
    /// Gets or sets 单次请求超时（秒）。
    /// </summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets 送入模型的最大正文字符数，超出部分截断。控制单页成本与延迟。
    /// </summary>
    public int MaxInputChars { get; set; } = 24000;

    /// <summary>
    /// Gets or sets 同时进行的模型请求上限。爬虫是并发的，不限流会把网关打满。
    /// </summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>
    /// Gets or sets 采样温度。
    /// </summary>
    public double Temperature { get; set; } = 0.1;

    /// <summary>
    /// Gets or sets 输出 token 上限。
    /// </summary>
    public int MaxOutputTokens { get; set; } = 1024;

    /// <summary>
    /// Gets or sets 结果缓存条目上限。同一页面同一提示重复调用时直接命中，避免重复计费。
    /// </summary>
    public int CacheEntries { get; set; } = 128;

    /// <summary>
    /// Gets or sets 失败后的熔断时长（秒）。期间所有调用直接走本地规则，不再打网关。
    /// </summary>
    public int CircuitBreakSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets 走模型前先跑规则抽取的内容长度门槛。规则抽取的正文达到该长度就不再调模型；
    /// 设为 0 表示每页都调模型（成本最高）。
    /// </summary>
    public int MinRuleContentChars { get; set; } = 300;

    /// <summary>
    /// Gets or sets a value indicating whether 结构分析是否也交给模型。默认关闭：
    /// 结构分析对抽取结果没有增益，只用于诊断，交给模型等于每页多一次调用。
    /// </summary>
    public bool AnalyzeStructureWithLlm { get; set; }

    /// <summary>
    /// Gets a value indicating whether 是否具备调用条件。本地 vLLM / Ollama 可以不配密钥，因此只强制要求地址与模型名。
    /// </summary>
    public bool IsConfigured => this.Enabled
        && !string.IsNullOrWhiteSpace(this.BaseUrl)
        && !string.IsNullOrWhiteSpace(this.Model);

    /// <summary>
    /// 解析实际使用的密钥：配置优先，其次环境变量。
    /// </summary>
    /// <returns>密钥，未配置时为空串。</returns>
    public string ResolveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(this.ApiKey))
        {
            return this.ApiKey.Trim();
        }

        var fromEnvironment = string.IsNullOrWhiteSpace(this.ApiKeyEnvironmentVariable)
            ? null
            : Environment.GetEnvironmentVariable(this.ApiKeyEnvironmentVariable);

        return fromEnvironment?.Trim() ?? string.Empty;
    }
}