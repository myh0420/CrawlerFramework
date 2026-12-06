// <copyright file="CapabilityProbe.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using System.IO;
using CrawlerFramework.CrawlerDownloader.Headless;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 能力体检状态。
/// </summary>
public enum CapabilityStatus
{
    /// <summary>
    /// 可用。
    /// </summary>
    Ok,

    /// <summary>
    /// 开了但没配上，会降级运行。
    /// </summary>
    Degraded,

    /// <summary>
    /// 缺组件，直接用不了。
    /// </summary>
    Unavailable,
}

/// <summary>
/// 单项能力体检结果。
/// </summary>
/// <param name="Name">能力名称。</param>
/// <param name="Status">状态。</param>
/// <param name="Detail">说明；不可用时写清怎么装。</param>
public sealed record CapabilityCheck(string Name, CapabilityStatus Status, string Detail);

/// <summary>
/// 一次体检的汇总结果。
/// </summary>
/// <param name="Checks">各项明细。</param>
public sealed record CapabilityReport(IReadOnlyList<CapabilityCheck> Checks)
{
    /// <summary>
    /// Gets a value indicating whether 有任何一项不健康。
    /// </summary>
    public bool HasIssues => this.Checks.Any(c => c.Status != CapabilityStatus.Ok);

    /// <summary>
    /// Gets 面向用户的告警文案（只包含非 Ok 的项）。
    /// </summary>
    public IReadOnlyList<string> Warnings => this.Checks
        .Where(c => c.Status != CapabilityStatus.Ok)
        .Select(c => $"{c.Name}：{c.Detail}")
        .ToArray();

    /// <summary>
    /// Gets 总体状态：有降级/缺失即 <c>degraded</c>。
    /// </summary>
    public string Status => this.HasIssues ? "degraded" : "healthy";
}

/// <summary>
/// 启动体检：只读探测存储、LLM、动态渲染与插件是否就绪。
/// </summary>
/// <remarks>
/// 设计取向是「缺失不拦启动，但必须说清楚」：抓取主链路在存储可用时就能工作，
/// 少一个浏览器不该让整个服务起不来；但也不能像以前那样静默降级——用户开了 AI 却一直在走规则抽取，
/// 或者爬了几千个 SPA 页只拿到壳页，却没有任何提示。
/// </remarks>
public sealed class CapabilityProbe
{
    /// <summary>
    /// 配置。
    /// </summary>
    private readonly IConfiguration configuration;

    /// <summary>
    /// 缓存锁。
    /// </summary>
    private readonly object gate = new ();

    /// <summary>
    /// 上一次体检结果。
    /// </summary>
    private CapabilityReport? cached;

    /// <summary>
    /// 上一次体检时间。
    /// </summary>
    private DateTime cachedAtUtc;

    /// <summary>
    /// 初始化 <see cref="CapabilityProbe"/> 类的新实例。
    /// </summary>
    /// <param name="configuration">配置。</param>
    public CapabilityProbe(IConfiguration configuration)
    {
        this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    /// <summary>
    /// 执行一次体检。
    /// </summary>
    /// <param name="forceRefresh">是否忽略缓存。</param>
    /// <returns>体检结果。</returns>
    /// <remarks>
    /// 默认带 30 秒缓存：<c>/health</c> 会被容器高频轮询，而存储项要真的写一次探针文件才能确认可写，
    /// 不缓存等于让探活变成持续的小文件读写。
    /// </remarks>
    public CapabilityReport Probe(bool forceRefresh = false)
    {
        lock (this.gate)
        {
            if (!forceRefresh && this.cached != null && DateTime.UtcNow - this.cachedAtUtc < TimeSpan.FromSeconds(30))
            {
                return this.cached;
            }

            var report = new CapabilityReport(
            [
                this.ProbeStorage(),
                this.ProbeLlm(),
                this.ProbeHeadless(),
                this.ProbePlugins(),
            ]);

            this.cached = report;
            this.cachedAtUtc = DateTime.UtcNow;
            return report;
        }
    }

    /// <summary>
    /// 存储：目录能不能写。这是唯一真正会挡抓取的一项。
    /// </summary>
    /// <returns>体检结果。</returns>
    private CapabilityCheck ProbeStorage()
    {
        var configuredPath = this.configuration["crawlerConfig:Storage:fileSystemPath"];
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return new CapabilityCheck("存储", CapabilityStatus.Ok, "内存存储");
        }

        try
        {
            var directory = Path.IsPathRooted(configuredPath)
                ? configuredPath
                : Path.Combine(AppContext.BaseDirectory, configuredPath);

            Directory.CreateDirectory(directory);

            // 只写一个探针文件再删掉：比起查权限位，这是唯一能确认“真能落盘”的办法
            var probeFile = Path.Combine(directory, $".capability-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probeFile, "ok");
            File.Delete(probeFile);

            return new CapabilityCheck("存储", CapabilityStatus.Ok, directory);
        }
        catch (Exception ex)
        {
            return new CapabilityCheck("存储", CapabilityStatus.Unavailable, $"目录不可写：{ex.Message}");
        }
    }

    /// <summary>
    /// LLM：开了就必须配全，否则实际仍是规则抽取。
    /// </summary>
    /// <returns>体检结果。</returns>
    private CapabilityCheck ProbeLlm()
    {
        var ai = this.configuration.GetSection("crawlerConfig:AI");
        if (!bool.TryParse(ai["enabled"], out var enabled) || !enabled)
        {
            return new CapabilityCheck("LLM 抽取", CapabilityStatus.Ok, "未启用，走规则抽取");
        }

        var baseUrl = ai["baseUrl"];
        var model = ai["model"];
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
        {
            return new CapabilityCheck(
                "LLM 抽取",
                CapabilityStatus.Degraded,
                "已启用但 baseUrl/model 为空，实际仍走规则抽取；补全配置后重启");
        }

        var environmentName = string.IsNullOrWhiteSpace(ai["apiKeyEnvironmentVariable"])
            ? "CRAWLER_LLM_API_KEY"
            : ai["apiKeyEnvironmentVariable"]!;

        if (string.IsNullOrWhiteSpace(ai["apiKey"]) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environmentName)))
        {
            return new CapabilityCheck(
                "LLM 抽取",
                CapabilityStatus.Degraded,
                $"已启用但缺少密钥：配置 apiKey，或设置环境变量 {environmentName}");
        }

        return new CapabilityCheck("LLM 抽取", CapabilityStatus.Ok, $"{model} @ {baseUrl}");
    }

    /// <summary>
    /// 动态渲染：浏览器装没装。这是最容易“配了但没生效”的一项。
    /// </summary>
    /// <returns>体检结果。</returns>
    private CapabilityCheck ProbeHeadless()
    {
        var headless = this.configuration.GetSection("crawlerConfig:Headless");
        if (bool.TryParse(headless["enabled"], out var enabled) && !enabled)
        {
            return new CapabilityCheck("动态渲染", CapabilityStatus.Ok, "已关闭，SPA 站点只会得到壳页");
        }

        var browsersPath = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        var installed = PlaywrightBrowserLocator.FindInstalledBrowser(browsersPath);

        if (installed == null)
        {
            return new CapabilityCheck(
                "动态渲染",
                CapabilityStatus.Unavailable,
                "未找到 Playwright Chromium：先执行 playwright install chromium，"
                + "或把 PLAYWRIGHT_BROWSERS_PATH 指向已安装目录后重启；否则 SPA 页面只能拿到壳页");
        }

        return new CapabilityCheck("动态渲染", CapabilityStatus.Ok, installed);
    }

    /// <summary>
    /// 插件：目录存在即视为就绪，具体 dll 的加载失败由引擎在启动爬取时逐条记录。
    /// </summary>
    /// <returns>体检结果。</returns>
    private CapabilityCheck ProbePlugins()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Plugins");
        if (!Directory.Exists(directory))
        {
            return new CapabilityCheck("插件", CapabilityStatus.Ok, "无插件目录，按内置功能运行");
        }

        try
        {
            var count = Directory.GetFiles(directory, "*.dll").Length;
            return new CapabilityCheck("插件", CapabilityStatus.Ok, $"{count} 个 dll：{directory}");
        }
        catch (Exception ex)
        {
            return new CapabilityCheck("插件", CapabilityStatus.Degraded, $"插件目录读取失败：{ex.Message}");
        }
    }
}