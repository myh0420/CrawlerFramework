// <copyright file="MonitorController.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Controllers;

using System.Diagnostics;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerCore.Diagnostics;
using CrawlerFramework.CrawlerCore.Exceptions;
using CrawlerFramework.CrawlerCore.Maintenance;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Diagnostics;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerMonitor.Filters;
using CrawlerFramework.CrawlerMonitor.Services;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// 监控控制器.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class MonitorController : ControllerBase
{

    /// <summary>
    /// 爬虫引擎.
    /// </summary>
    private readonly CrawlerEngine crawlerEngine;

    /// <summary>
    /// 存储提供程序.
    /// </summary>
    private readonly IStorageProvider storageProvider;

    /// <summary>
    /// 元数据存储.
    /// </summary>
    private readonly IMetadataStore metadataStore;

    /// <summary>
    /// 日志记录器.
    /// </summary>
    private readonly ILogger<MonitorController> logger;

    /// <summary>
    /// 能力体检.
    /// </summary>
    private readonly CapabilityProbe capabilityProbe;

    /// <summary>
    /// 配置（读取保留策略等运行时参数）.
    /// </summary>
    private readonly IConfiguration? configuration;

    /// <summary>
    /// 内容块回收器（合并运维入口用；未注册时为 null）.
    /// </summary>
    private readonly BlobGarbageCollector? blobGarbageCollector;

    /// <summary>
    /// 破坏性动作的二次确认令牌（未注册时为 null，此时"引用集为空也照删"不可用）.
    /// </summary>
    private readonly MaintenanceConfirmationStore? confirmationStore;

    /// <summary>
    /// 后台维护任务的运行状态（未注册时为 null，此时 /status 不带 maintenance 段）.
    /// </summary>
    private readonly MaintenanceStatusRegistry? maintenanceStatus;

    /// <summary>
    /// 存储初始化状态（未注册时为 null，视为"已就绪"，保持旧行为）.
    /// </summary>
    private readonly StorageStartupState? storageStartup;

    /// <summary>
    /// 壳页按域名诊断（未注册时为 null，此时 /diagnostics/shell 回 enabled=false）.
    /// </summary>
    private readonly ShellPageDiagnostics? shellDiagnostics;

    /// <summary>
    /// 字段选择器命中率统计（未注册时为 null，此时 /diagnostics/selectors 回 enabled=false）.
    /// </summary>
    private readonly CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics? selectorDiagnostics;

    /// <summary>
    /// 代理供应商续期器（未注册时为 null，此时 /proxies 的 supplier 段为 null）.
    /// </summary>
    private readonly CrawlerFramework.CrawlerDownloader.Services.ProxyPoolRefresher? proxyPoolRefresher;

    /// <summary>
    /// 薄正文按域名的诊断（未注册时为 null，此时 /diagnostics/thin 回 enabled=false）.
    /// </summary>
    private readonly ThinContentDiagnostics? thinContentDiagnostics;

    /// <summary>
    /// 运行期失败账本（未注册时为 null，此时 /errors/statistics 不带 runtime 段）.
    /// </summary>
    private readonly CrawlerFramework.CrawlerCore.Metrics.RunFailureLedger? failureLedger;

    /// <summary>
    /// 限速冷却登记（未注册时为 null，此时 runtime 段不带 rateLimitedWaiting）
    /// </summary>
    private readonly CrawlerFramework.CrawlerCore.Metrics.RateLimitWaitRegistry? rateLimitWaitRegistry;

    /// <summary>
    /// 当前生效的正文最小长度阈值（0 = 不判），只用于把"诊断为什么是空的"说清楚.
    /// </summary>
    private readonly int minContentLength;

    /// <summary>
    /// 反爬规避服务（用来读/存会话 Cookie；未注册时为 null）.
    /// </summary>
    private readonly IAntiBotEvasionService? antiBotEvasionService;

    /// <summary>
    /// 代理管理器（未注册时为 null，此时 /proxies 回 enabled=false）.
    /// </summary>
    private readonly CrawlerFramework.CrawlerDownloader.Services.ProxyManager? proxyManager;

    /// <summary>
    /// 代理健康巡检（未注册时为 null，此时不报 health 段）.
    /// </summary>
    private readonly CrawlerFramework.CrawlerDownloader.Services.ProxyHealthMonitor? proxyHealthMonitor;

    /// <summary>
    /// 配置服务：<c>control/start</c> 请求体不带种子时，从这里补上配置页里填的起始网址.
    /// </summary>
    private readonly CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration.IConfigService? configService;

    /// <summary>
    /// 活动环形缓冲：页面后开时靠它补出「最近活动」（未注册时为 null，此时 activity 端点回空数组）.
    /// </summary>
    private readonly CrawlerFramework.CrawlerCore.Monitoring.ActivityJournal? activityJournal;

    /// <summary>
    /// 初始化 <see cref="MonitorController"/> 类的新实例.
    /// </summary>
    /// <param name="crawlerEngine">爬虫引擎.</param>
    /// <param name="storageProvider">存储提供程序.</param>
    /// <param name="metadataStore">元数据存储.</param>
    /// <param name="capabilityProbe">能力体检.</param>
    /// <param name="logger">日志记录器.</param>
    /// <param name="configuration">配置.</param>
    /// <param name="blobGarbageCollector">内容块回收器.</param>
    /// <param name="confirmationStore">二次确认令牌.</param>
    /// <param name="maintenanceStatus">维护任务运行状态.</param>
    /// <param name="storageStartup">存储初始化状态.</param>
    /// <param name="shellDiagnostics">壳页按域名诊断.</param>
    /// <param name="antiBotEvasionService">反爬规避服务（会话 Cookie）.</param>
    /// <param name="proxyManager">代理管理器.</param>
    /// <param name="proxyHealthMonitor">代理健康巡检.</param>
    /// <param name="selectorDiagnostics">字段选择器命中率统计.</param>
    /// <param name="proxyPoolRefresher">代理供应商续期器.</param>
    /// <param name="thinContentDiagnostics">薄正文按域名诊断.</param>
    /// <param name="failureLedger">运行期失败账本（未注册时为 null，此时 /errors/statistics 不带 runtime 段）.</param>
    /// <param name="rateLimitWaitRegistry">限速冷却登记（未注册时为 null，此时 runtime 段不带 rateLimitedWaiting）.</param>
    /// <param name="configService">配置服务：<c>control/start</c> 不带种子时从这里补齐（未注册时为 null）.</param>
    /// <param name="activityJournal">活动环形缓冲（未注册时为 null，此时 activity/recent 回空数组）.</param>
    public MonitorController(CrawlerEngine crawlerEngine, IStorageProvider storageProvider,
        IMetadataStore metadataStore, CapabilityProbe capabilityProbe, ILogger<MonitorController> logger,
        IConfiguration? configuration = null, BlobGarbageCollector? blobGarbageCollector = null,
        MaintenanceConfirmationStore? confirmationStore = null,
        MaintenanceStatusRegistry? maintenanceStatus = null,
        StorageStartupState? storageStartup = null,
        ShellPageDiagnostics? shellDiagnostics = null,
        IAntiBotEvasionService? antiBotEvasionService = null,
        CrawlerFramework.CrawlerDownloader.Services.ProxyManager? proxyManager = null,
        CrawlerFramework.CrawlerDownloader.Services.ProxyHealthMonitor? proxyHealthMonitor = null,
        CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics? selectorDiagnostics = null,
        CrawlerFramework.CrawlerDownloader.Services.ProxyPoolRefresher? proxyPoolRefresher = null,
        ThinContentDiagnostics? thinContentDiagnostics = null,
        CrawlerFramework.CrawlerCore.Metrics.RunFailureLedger? failureLedger = null,
        CrawlerFramework.CrawlerCore.Metrics.RateLimitWaitRegistry? rateLimitWaitRegistry = null,
        CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration.IConfigService? configService = null,
        CrawlerFramework.CrawlerCore.Monitoring.ActivityJournal? activityJournal = null)
    {
        this.crawlerEngine = crawlerEngine ?? throw new ArgumentNullException(nameof(crawlerEngine), "爬虫引擎参数不能为空");
        this.storageProvider = storageProvider ?? throw new ArgumentNullException(nameof(storageProvider), "存储提供程序参数不能为空");
        this.metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore), "元数据存储参数不能为空");
        this.capabilityProbe = capabilityProbe ?? throw new ArgumentNullException(nameof(capabilityProbe), "能力体检参数不能为空");
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger), "日志记录器参数不能为空");
        this.configuration = configuration;
        this.blobGarbageCollector = blobGarbageCollector;
        this.confirmationStore = confirmationStore;
        this.maintenanceStatus = maintenanceStatus;
        this.storageStartup = storageStartup;
        this.shellDiagnostics = shellDiagnostics;
        this.antiBotEvasionService = antiBotEvasionService;
        this.proxyManager = proxyManager;
        this.proxyHealthMonitor = proxyHealthMonitor;
        this.selectorDiagnostics = selectorDiagnostics;
        this.proxyPoolRefresher = proxyPoolRefresher;
        this.thinContentDiagnostics = thinContentDiagnostics;
        this.failureLedger = failureLedger;
        this.rateLimitWaitRegistry = rateLimitWaitRegistry;
        this.configService = configService;
        this.activityJournal = activityJournal;
        this.minContentLength = ReadMinContentLength(configuration);
    }

    /// <summary>
    /// 获取爬虫状态.
    /// </summary>
    /// <returns>爬虫状态.</returns>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus()
    {
        try
        {
            // 存储还没就绪时不要去查 COUNT：那条 SQL 会卡在初始化持有的锁上，
            // 冷启动 MySQL 建表 26s，仪表盘就会挂 26s 超时——看起来像"服务挂了"。
            // 这里直接答"未就绪"，totalProcessed 给 null（≠ 0：0 是"真的没有记录"）。
            var startup = this.storageStartup?.Snapshot();
            var storageReady = startup?.Ready ?? true;

            // 存储"启动时建目录成功"不等于"运行时可读"：目录被改权限、磁盘被摘、
            // 句柄耗尽都会让 COUNT 抛。原来这一抛就整个 /status 500，body 还是
            // {"error":"Access to the path 'D:\\...' is denied."} —— 首页轮询入口既拿不到数字、
            // 又把本机绝对路径回给了调用方。现在分成两件事：历史计数读不出来就标 storageAvailable=false，
            // 内存口径（运行状态/去重/维护任务/代理池）照常返回。
            long? totalProcessed = null;
            var storageAvailable = false;
            var storageUnreadable = false;
            string? storageNote = null;

            if (storageReady)
            {
                try
                {
                    totalProcessed = await this.storageProvider.GetTotalCountAsync();
                    storageAvailable = true;
                }
                catch (Exception countEx) when (countEx is not OperationCanceledException)
                {
                    // 完整异常进日志（含路径，本地排障需要），响应里只给固定说明
                    this.logger.LogError(countEx, "Failed to read stored url count for status endpoint");
                    storageUnreadable = true;
                    storageNote = "存储读取失败：历史计数不可用，内存口径（运行状态/去重/维护/代理）仍然有效；详情见服务端日志";
                }
            }
            else
            {
                storageNote = "存储仍在初始化：历史计数暂不可用，内存口径仍然有效";
            }

            var status = new
            {
                this.crawlerEngine.IsRunning,
                TotalProcessed = totalProcessed,
                StorageReady = storageReady,

                // 与 StorageReady 分开：Ready 说的是"初始化完了"，Available 说的是"现在读得动"
                StorageAvailable = storageAvailable,
                StorageNote = storageNote,

                // 第 79 项：读不动时这个字段也报 Unreadable，与 503 响应体的 storageState 同一套取值
                // （此前只回 gate 阶段，出现过 storageState:"Ready" + storageAvailable:false 并列自相矛盾）
                StorageState = storageUnreadable ? "Unreadable" : startup?.Phase.ToString(),
                StorageInitSeconds = startup?.ElapsedSeconds,
                MemoryUsage = GC.GetTotalMemory(false) / 1024 / 1024,
                ThreadCount = Process.GetCurrentProcess().Threads.Count,

                // 去重是本轮运行内的计数，不是存储统计：不放进 /statistics，
                // 免得又出现"派生快照被当成查询结果"那类口径混用
                Dedup = new
                {
                    total = this.crawlerEngine.DuplicateCount,
                    fingerprints = this.crawlerEngine.FingerprintCount,
                    byGroup = this.crawlerEngine.DuplicateCountByGroup,
                },

                // 三个定时维护任务的上次/下次/结果：以前只能翻日志，现在一个接口就能答
                // "它昨晚跑了吗、跑成没跑成、还欠多少、下次什么时候"
                Maintenance = this.maintenanceStatus?.Snapshot(),

                // 代理池与巡检：全在内存里，存储没就绪也能答。
                // "代理开没开、还有几个能用、巡检到底跑没跑"以前只有 /proxies 能答，
                // 而看板上第一个被打开的是 /status。
                Proxy = this.BuildProxySummary(),
            };

            return this.Ok(status);
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get crawler status");
        }
    }

    /// <summary>
    /// 获取统计信息.
    /// </summary>
    /// <param name="domain">要获取统计信息的域名（可选）.</param>
    /// <param name="includeContent">
    /// 是否把最近列表里的正文一起返回（默认 false）.
    /// </param>
    /// <returns>统计信息.</returns>
    /// <remarks>
    /// <para>
    /// <paramref name="includeContent"/> 默认关闭：这个接口被首页每 5 秒轮询一次，
    /// 而 <see cref="CrawlResult.DownloadResult"/> 里带着整页 <c>Content</c> 与 <c>RawData</c>。
    /// 第 123 项实测：10 条最近记录就能把响应撑到 185 KB（其中 6 条本机页面各 40–64 KB），
    /// 页面只要 url / 长度 / 类型 / 成功与否，正文一份都用不上。
    /// </para>
    /// <para>
    /// 默认按"瘦投影"返回（字段形状见 <see cref="ProjectRecent"/>），需要正文时显式传
    /// <c>?includeContent=true</c>。刻意不用"删除 Content 属性"的做法：
    /// 那是别人读存储的公共模型，改它会波及导出与重放链路。
    /// </para>
    /// </remarks>
    [HttpGet("statistics")]
    public async Task<IActionResult> GetStatistics(
        [FromQuery] string? domain = null,
        [FromQuery] bool includeContent = false)
    {
        try
        {
            // 存储还在初始化：直接答 503 + Retry-After，别去排队等初始化持有的锁
            // （MySQL 冷启动实测排队 13.78s，面板按 5s 超时会误判成"服务异常"）
            var notReady = this.StorageNotReady();
            if (notReady != null)
            {
                return notReady;
            }

            // totalUrls 只读内存索引，recentUrls 要读内容文件 —— 后者读不动不该拖垮前者。
            // 第 79 项之前这里整体 503 或整体 200：前者丢掉真实的总数，后者给出
            // "totalUrls:1 + recentUrls:[]" 却不说明为什么。现在分开给：
            // 总数照实返回，最近列表读不到就标 recentUrlsAvailable:false。
            var total = await this.storageProvider.GetTotalCountAsync();

            IEnumerable<CrawlResult> recentUrls;
            var recentUrlsAvailable = true;
            try
            {
                // 以前 domain 为空就返回空数组；默认给最近 10 条，别再让首页拿不到东西
                recentUrls = domain != null
                    ? await this.storageProvider.GetByDomainAsync(domain, 10)
                    : await this.storageProvider.GetRecentAsync(0, 10);
            }
            catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
            {
                recentUrlsAvailable = false;
                recentUrls = Array.Empty<CrawlResult>();
                this.logger.LogWarning(
                    ex,
                    "Statistics: 最近列表读不动，仅返回总数（total={Total}）；recentUrlsAvailable=false",
                    total);
            }

            var stats = new
            {
                TotalUrls = total,
                RecentUrls = ProjectRecent(recentUrls, includeContent),
                RecentUrlsAvailable = recentUrlsAvailable,
                Memory = new
                {
                    Used = GC.GetTotalMemory(false) / 1024 / 1024,
                    Total = Environment.WorkingSet / 1024 / 1024,
                },
                Timestamp = DateTime.UtcNow,
            };

            return this.Ok(stats);
        }
        catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
        {
            // 读不动不是"服务端有 bug"：503 + Retry-After，面板据此提示而不是报故障（500 会让首页停在上一次的数字）
            return StorageGateResponse.FromReadFailure(this, this.logger, ex, "Failed to get statistics");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get statistics");
        }
    }

    /// <summary>
    /// 最近的引擎活动（进程内环形缓冲），供页面后开时补出「最近活动」.
    /// <para>
    /// 背景：那些行原本只由 SignalR 实时推来，没有回溯来源。于是「已抓取网址」能靠
    /// <c>statistics.recentUrls</c> 铺出历史，旁边的「最近活动」却永远是空的——
    /// 看着像日志坏了，其实只是没地方问。
    /// </para>
    /// <para>
    /// 只活在进程内、不落盘：它回答的是"我刚打开这个窗口，刚才发生了什么"，
    /// 不是审计。进程重启后回空是正确语义（重启前的事在 <c>logs\</c> 里）。
    /// </para>
    /// </summary>
    /// <param name="top">要几条，默认 60；上限是缓冲容量.</param>
    /// <returns>活动记录（按时间升序，最老的在前）.</returns>
    [HttpGet("activity/recent")]
    public IActionResult GetRecentActivity([FromQuery] int top = 60)
    {
        try
        {
            if (this.activityJournal == null)
            {
                return this.Ok(new
                {
                    Entries = Array.Empty<object>(),
                    Available = false,
                    Capacity = 0,
                    Note = "活动缓冲没有注册，这个窗口只能看到实时推送",
                });
            }

            var take = Math.Clamp(top, 1, this.activityJournal.Capacity);
            var entries = this.activityJournal.Recent(take)
                .Select(a => new
                {
                    At = a.At,
                    Kind = a.Kind,
                    Url = a.Url,
                    Detail = a.Detail,
                    Message = a.Message,
                    ContentLength = a.ContentLength,
                    Count = a.Count,
                })
                .ToList();

            return this.Ok(new
            {
                Entries = entries,
                Available = true,
                Capacity = this.activityJournal.Capacity,
                Total = this.activityJournal.Count,
            });
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get recent activity");
        }
    }

    /// <summary>
    /// 把最近列表投影成接口用的瘦形状：去掉 Content / RawData / ApiResponses / Headers.
    /// </summary>
    /// <param name="recent">存储读出来的最近记录.</param>
    /// <param name="includeContent">是否带上正文（默认不带）.</param>
    /// <returns>可直接序列化的对象列表.</returns>
    private static List<object> ProjectRecent(IEnumerable<CrawlResult> recent, bool includeContent)
    {
        var list = new List<object>();
        foreach (var item in recent)
        {
            var req = item.Request;
            var dl = item.DownloadResult;
            list.Add(new
            {
                Request = req == null
                    ? null
                    : new
                    {
                        req.Url,
                        req.Depth,
                        req.Referrer,
                        req.Method,
                    },
                DownloadResult = dl == null
                    ? null
                    : new
                    {
                        dl.Url,
                        dl.FinalUrl,
                        dl.ContentLength,
                        dl.ContentType,
                        dl.IsSuccess,
                        dl.StatusCode,
                        dl.ContentSha256,
                        dl.NotModified,
                        dl.ContentQuality,
                        dl.ErrorType,
                        dl.ErrorMessage,
                        dl.RequestId,
                        dl.DownloadTimeMs,
                        dl.IsTruncated,
                        // 只有显式要求时才带正文：这两个字段就是 185 KB 的来源
                        Content = includeContent ? dl.Content : null,
                    },
                item.ProcessedAt,
            });
        }

        return list;
    }

    /// <summary>
    /// 获取最近URL.
    /// </summary>
    /// <param name="page">页码（可选，默认值为1）.</param>
    /// <param name="pageSize">每页数量（可选，默认值为50）.</param>
    /// <returns>最近URL列表.</returns>
    [HttpGet("urls")]
    public async Task<IActionResult> GetUrls([FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        try
        {
            var notReady = this.StorageNotReady();
            if (notReady != null)
            {
                return notReady;
            }

            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 500);

            // 真正的分页：offset/limit 下推到存储，不再"拉 1000 条再 Skip"
            var urls = await this.storageProvider.GetRecentAsync((page - 1) * pageSize, pageSize);
            var total = await this.storageProvider.GetTotalCountAsync();

            return this.Ok(new
            {
                Page = page,
                PageSize = pageSize,
                Total = total,
                TotalPages = total > 0 ? (int)Math.Ceiling((double)total / pageSize) : 0,
                Urls = urls.Select(r => new
                {
                    r.Request.Url,
                    r.ProcessedAt,
                    r.DownloadResult.StatusCode,
                    r.DownloadResult.ContentType,
                    ContentLength = r.DownloadResult.ContentLength,
                    r.DownloadResult.IsSuccess,
                }),
            });
        }
        catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
        {
            return StorageGateResponse.FromReadFailure(this, this.logger, ex, "Failed to get URLs");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get URLs");
        }
    }

    /// <summary>
    /// 获取URL详情.
    /// </summary>
    /// <param name="url">要获取详情的URL.</param>
    /// <returns>URL详情.</returns>
    [HttpGet("urls/{url}")]
    public async Task<IActionResult> GetUrlDetails(string url)
    {
        try
        {
            var notReady = this.StorageNotReady();
            if (notReady != null)
            {
                return notReady;
            }

            var result = await this.storageProvider.GetByUrlAsync(url);
            if (result == null)
            {
                return this.NotFound();
            }

            return this.Ok(result);
        }
        catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
        {
            return StorageGateResponse.FromReadFailure(this, this.logger, ex, "Failed to get URL details");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get URL details");
        }
    }

    /// <summary>
    /// 获取启动体检结果：存储、LLM、动态渲染、插件是否就绪.
    /// </summary>
    /// <returns>能力体检结果.</returns>
    [HttpGet("capabilities")]
    public IActionResult GetCapabilities()
    {
        try
        {
            var report = this.capabilityProbe.Probe();
            return this.Ok(new
            {
                report.Status,
                report.Warnings,
                Checks = report.Checks.Select(c => new
                {
                    c.Name,
                    Status = c.Status.ToString(),
                    c.Detail,
                }),
            });
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to probe capabilities");
        }
    }

    /// <summary>
    /// 跨页检索已捕获的后台接口（对标 Scrapling 的 network.search）.
    /// </summary>
    /// <param name="q">关键字，匹配接口地址、页面地址与响应体摘要.</param>
    /// <param name="host">限定页面所属域名.</param>
    /// <param name="limit">返回条数上限，最大 500.</param>
    /// <returns>索引条目；存储后端不支持时返回 supported=false.</returns>
    [HttpGet("api-responses")]
    public async Task<IActionResult> SearchApiResponses(
        [FromQuery] string? q = null,
        [FromQuery] string? host = null,
        [FromQuery] int limit = 50)
    {
        try
        {
            var notReady = this.StorageNotReady();
            if (notReady != null)
            {
                return notReady;
            }

            if (this.storageProvider is not IApiResponseIndex index)
            {
                return this.Ok(new
                {
                    supported = false,
                    total = 0,
                    items = Array.Empty<object>(),
                    hint = "当前存储后端没有实现接口索引（文件 / SQLite / MySQL 已支持）",
                });
            }

            var items = await index.SearchApiResponsesAsync(q, host, limit, this.HttpContext.RequestAborted);
            return this.Ok(new
            {
                supported = true,
                total = items.Count,
                items,
            });
        }
        catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
        {
            // 第 79 项补齐：本端点是最后一个漏网的读存储端点，权限/磁盘故障时原本答 500
            return StorageGateResponse.FromReadFailure(this, this.logger, ex, "Failed to search captured API responses");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to search captured API responses");
        }
    }

    /// <summary>
    /// 用已落盘的 content 文件重建接口索引.
    /// </summary>
    /// <remarks>
    /// 索引是派生数据，旧版本写入的行没有响应体摘要，无法按内容检索；
    /// 升级后调用一次即可把历史数据补齐，不需要重新抓站.
    /// </remarks>
    /// <param name="applyRetention">是否在重建时套用保留策略；为空时按配置的 enabled 决定.</param>
    /// <param name="days">保留天数；为空时取配置值.</param>
    /// <param name="max">最多保留条数；为空时取配置值，小于等于 0 表示不限.</param>
    /// <returns>重建结果；存储后端不支持时返回 supported=false.</returns>
    [HttpPost("api-responses/reindex")]
    public async Task<IActionResult> RebuildApiResponseIndex(
        [FromQuery] bool? applyRetention = null,
        [FromQuery] int? days = null,
        [FromQuery] int? max = null)
    {
        try
        {
            if (this.storageProvider is not IApiResponseIndex index)
            {
                return this.Ok(new
                {
                    supported = false,
                    rebuilt = 0,
                    hint = "当前存储后端没有实现接口索引（文件 / SQLite / MySQL 已支持）",
                });
            }

            var retention = this.ReadApiIndexRetention();
            var useRetention = applyRetention ?? retention?.Enabled ?? false;

            ApiIndexPruneOptions? filter = null;
            if (useRetention)
            {
                filter = new ApiIndexPruneOptions
                {
                    CutoffUtc = DateTime.UtcNow.AddDays(-Math.Max(1, days ?? retention?.RetentionDays ?? 30)),
                    MaxEntries = max ?? retention?.MaxEntries ?? 0,
                    // 重建本来就要落盘，dryRun 对这里只影响调用方是否想先算一遍
                    DryRun = false,
                };
            }

            var count = await index.RebuildApiIndexAsync(filter, this.HttpContext.RequestAborted);
            return this.Ok(new
            {
                supported = true,
                rebuilt = count,
                retentionApplied = filter != null,
                days = filter == null ? (int?)null : Math.Max(1, days ?? retention?.RetentionDays ?? 30),
                max = filter?.MaxEntries,
            });
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to rebuild API response index");
        }
    }

    /// <summary>
    /// 读取接口索引的保留配置.
    /// </summary>
    /// <returns>配置；未配置时返回 null.</returns>
    private ApiIndexRetentionConfig? ReadApiIndexRetention()
    {
        // 文件后端的默认上限比 SQL 低一半：整份索引常驻内存，见 ApiIndexRetentionDefaults

        return ApiIndexRetentionConfigReader.Read(this.configuration, this.storageProvider);
    }

    /// <summary>
    /// 按保留期与条数上限裁剪接口索引.
    /// </summary>
    /// <remarks>
    /// 索引只增不改，长期跑会无限增长。这里给运维一个手动入口，
    /// 定时清理走 <c>crawlerConfig:Storage:ApiIndexRetention</c>。
    /// 默认 dryRun=true，只返回预计删除条数，确认后再显式关闭.
    /// </remarks>
    /// <param name="days">保留天数，按抓取时间；小于 1 时按 30 天.</param>
    /// <param name="max">最多保留条数；为空时取配置值，小于等于 0 表示不限.</param>
    /// <param name="dryRun">是否只统计不删除.</param>
    /// <param name="confirmToken">dryRun=false 所需的二次确认令牌（先不带它调用一次换取）.</param>
    /// <returns>删除（dryRun 时为预计删除）的条目数；后端不支持时 supported=false.</returns>
    [HttpPost("api-responses/prune")]
    public async Task<IActionResult> PruneApiResponseIndex(
        [FromQuery] int days = 30,
        [FromQuery] int? max = null,
        [FromQuery] bool dryRun = true,
        [FromQuery] string? confirmToken = null)
    {
        try
        {
            if (this.storageProvider is not IApiResponseIndex index)
            {
                return this.Ok(new
                {
                    supported = false,
                    removed = 0,
                    hint = "当前存储后端没有实现接口索引（文件 / SQLite / MySQL 已支持）",
                });
            }

            var retentionDays = days < 1 ? 30 : days;

            // 不传 max 时按配置走：否则"只按天数"会把这轮之外的条数全删掉，
            // 与后台定时清理的口径不一致（端点曾经把 max 默认成 0 = 不限）
            var retention = this.ReadApiIndexRetention();
            var effectiveMax = max ?? retention?.MaxEntries ?? 0;

            // 与另外两个入口共用一套确认规则：真删才要令牌，令牌绑定"删多少"
            var gate = this.EnforceDestructiveConfirmation(
                dryRun,
                MaintenanceConfirmScopes.ApiIndexPrune(retentionDays, effectiveMax),
                confirmToken,
                "裁剪接口索引会真的删掉条目");
            if (gate != null)
            {
                return gate;
            }

            var removed = await index.PruneApiIndexAsync(
                new ApiIndexPruneOptions
                {
                    CutoffUtc = DateTime.UtcNow.AddDays(-retentionDays),
                    MaxEntries = effectiveMax,
                    DryRun = dryRun,
                },
                this.HttpContext.RequestAborted);

            return this.Ok(new
            {
                supported = true,
                dryRun,
                days = retentionDays,
                max = effectiveMax,
                maxFromConfig = max == null && retention != null,
                removed,
            });
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to prune API response index");
        }
    }

    /// <summary>
    /// 清理历史原始字节（RawData）.
    /// </summary>
    /// <remarks>
    /// <para>只清 <c>RawData</c>，保留解码后的正文和内容块引用；默认 dryRun=true 只报数字。
    /// 定时清理走 <c>crawlerConfig:Storage:RawDataCleanup</c>。</para>
    /// <para>爬虫运行时拒绝执行：文件后端要重写整份 JSON，与正在写入的结果会互相覆盖。</para>
    /// </remarks>
    /// <param name="days">保留天数，按处理时间；小于 1 时按 30 天.</param>
    /// <param name="max">单轮最多处理条数；小于等于 0 表示不限.</param>
    /// <param name="dryRun">是否只统计不删除.</param>
    /// <param name="confirmToken">dryRun=false 所需的二次确认令牌（先不带它调用一次换取）.</param>
    /// <returns>清理统计；后端不支持时 supported=false.</returns>
    [HttpPost("raw-data/cleanup")]
    public async Task<IActionResult> CleanupRawData(
        [FromQuery] int days = 30,
        [FromQuery] int max = 5000,
        [FromQuery] bool dryRun = true,
        [FromQuery] string? confirmToken = null)
    {
        try
        {
            if (this.storageProvider is not IRawDataMaintenance maintenance)
            {
                return this.Ok(new
                {
                    supported = false,
                    hint = "当前存储后端不支持原地清理 RawData（文件 / SQLite / MySQL 已支持，MongoDB 未实现）",
                });
            }

            if (this.crawlerEngine.CurrentStatus == CrawlerStatus.Running)
            {
                return this.Conflict(new
                {
                    supported = true,
                    error = "爬虫正在运行，请先停止再清理：清理会重写正在写入的记录",
                });
            }

            var retentionDays = days < 1 ? 30 : days;

            // 与另外两个入口共用一套确认规则：真删才要令牌，令牌绑定"删多少"
            var gate = this.EnforceDestructiveConfirmation(
                dryRun,
                MaintenanceConfirmScopes.RawDataCleanup(retentionDays, max),
                confirmToken,
                "清理历史 RawData 会真的清空原始字节");
            if (gate != null)
            {
                return gate;
            }

            var result = await maintenance.ClearRawDataAsync(
                new RawDataCleanupOptions
                {
                    CutoffUtc = DateTime.UtcNow.AddDays(-retentionDays),
                    MaxRecords = max,
                    DryRun = dryRun,
                },
                this.HttpContext.RequestAborted);

            return this.Ok(new
            {
                supported = true,
                dryRun = result.DryRun,
                days = retentionDays,
                max,
                scanned = result.Scanned,
                eligible = result.Eligible,
                selected = result.Selected,
                cleared = result.Cleared,
                estimatedBytesFreed = result.EstimatedBytesFreed,
                failures = result.Failures,
                elapsedMs = result.ElapsedMilliseconds,

                // 明细最多 20 条：够定位"动了哪些"，总数仍看 cleared
                affectedUrls = result.AffectedUrls,
                affectedUrlsTruncated = result.AffectedUrls.Count < (result.DryRun ? result.Selected : result.Cleared),

                // 落后多少：>0 说明这一轮被 max 截断，保留策略尚未真正落地
                remaining = result.Remaining,
            });
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to clean up historical raw data");
        }
    }

    /// <summary>
    /// 合并运维入口：一次调用完成"历史原始字节清理"与"孤儿内容块回收".
    /// </summary>
    /// <remarks>
    /// <para>存在的理由：这两件事原来各有一个入口（<c>raw-data/cleanup</c> 与命令行 <c>blob-gc</c>），
    /// 而它们的适用时机完全一样——都要爬虫停止、都在维护窗口里跑。分开放的结果是运维得记住两个
    /// 地方、两次确认，还容易只做一半（清了 RawData 忘了回收 blob）。</para>
    /// <para>本端点不替代旧入口：<c>raw-data/cleanup</c> 与 <c>blob-gc</c> 保持原样，
    /// 这里只是多一个"两个一起做"的入口，返回体按 <c>rawData</c> / <c>blobs</c> 分节报告。</para>
    /// <para>危险开关 <c>allowEmptyReferenceSet=true</c> 需要二次确认：先不带 <c>confirmToken</c> 调用一次，
    /// 返回 <c>428</c> 与一个 5 分钟内一次性有效的令牌；再带同一个 <c>target</c> 与 <c>confirmToken</c> 调用才真正执行。
    /// 令牌绑定 <c>target</c>，换目标需重新获取。</para>
    /// </remarks>
    /// <param name="target">执行对象：all（默认）/ rawdata / blobs.</param>
    /// <param name="days">RawData 保留天数，按处理时间；小于 1 时按 30 天.</param>
    /// <param name="max">RawData 单轮最多处理条数；小于等于 0 表示不限.</param>
    /// <param name="dryRun">是否只统计不删除，默认 true.</param>
    /// <param name="allowEmptyReferenceSet">blobs 段：允许在"一条引用都没读到"时也删（默认 false，防连错库自毁）.</param>
    /// <param name="confirmToken">allowEmptyReferenceSet 生效所需的二次确认令牌（先不带它调用一次换取）.</param>
    /// <returns>分节统计.</returns>
    [HttpPost("maintenance/cleanup")]
    public async Task<IActionResult> RunMaintenanceCleanup(
        [FromQuery] string? target = "all",
        [FromQuery] int days = 30,
        [FromQuery] int max = 5000,
        [FromQuery] bool dryRun = true,
        [FromQuery] bool allowEmptyReferenceSet = false,
        [FromQuery] string? confirmToken = null)
    {
        var normalized = (target ?? "all").Trim().ToLowerInvariant();
        var runRawData = normalized is "all" or "rawdata" or "raw-data";
        var runBlobs = normalized is "all" or "blobs" or "blob";
        if (!runRawData && !runBlobs)
        {
            return this.BadRequest(new
            {
                error = "target 只支持 all / rawdata / blobs",
                target,
            });
        }

        if (this.crawlerEngine.CurrentStatus == CrawlerStatus.Running)
        {
            return this.Conflict(new
            {
                error = "爬虫正在运行，请先停止再清理：两件事都会动到正在写入的记录或内容块",
            });
        }

        // 越权删除的闸：三个入口共用一套规则——dryRun=false 就要令牌，
        // 令牌绑定"删什么 + 删多少"，改 target 或改 days/max 都得重新换
        var retentionDays = days < 1 ? 30 : days;
        var gate = this.EnforceDestructiveConfirmation(
            dryRun,
            MaintenanceConfirmScopes.MaintenanceCleanup(
                normalized,
                retentionDays,
                max,
                runBlobs && allowEmptyReferenceSet),
            confirmToken,
            allowEmptyReferenceSet && runBlobs
                ? "allowEmptyReferenceSet=true 会删掉所有未被引用的内容块"
                : "维护清理会真的删除数据");
        if (gate != null)
        {
            return gate;
        }

        object? rawDataSection = null;
        object? blobsSection = null;

        if (runRawData)
        {
            if (this.storageProvider is not IRawDataMaintenance maintenance)
            {
                rawDataSection = new
                {
                    supported = false,
                    hint = "当前存储后端不支持原地清理 RawData（文件 / SQLite / MySQL 已支持，MongoDB 未实现）",
                };
            }
            else
            {
                try
                {
                    var result = await maintenance.ClearRawDataAsync(
                        new RawDataCleanupOptions
                        {
                            CutoffUtc = DateTime.UtcNow.AddDays(-retentionDays),
                            MaxRecords = max,
                            DryRun = dryRun,
                        },
                        this.HttpContext.RequestAborted);

                    rawDataSection = new
                    {
                        supported = true,
                        days = retentionDays,
                        max,
                        scanned = result.Scanned,
                        eligible = result.Eligible,
                        selected = result.Selected,
                        cleared = result.Cleared,
                        estimatedBytesFreed = result.EstimatedBytesFreed,
                        failures = result.Failures,
                        elapsedMs = result.ElapsedMilliseconds,
                        affectedUrls = result.AffectedUrls,
                        affectedUrlsTruncated = result.AffectedUrls.Count < (result.DryRun ? result.Selected : result.Cleared),
                        remaining = result.Remaining,
                    };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this.logger.LogError(ex, "Failed to clean up historical raw data in maintenance endpoint");
                    rawDataSection = new { supported = true, error = SafeErrorText.Sanitize(ex.Message) };
                }
            }
        }

        if (runBlobs)
        {
            if (this.blobGarbageCollector == null)
            {
                blobsSection = new
                {
                    supported = false,
                    hint = "未注册 ContentBlobStore / BlobGarbageCollector，当前进程没有内容块仓库可回收",
                };
            }
            else
            {
                try
                {
                    // 定时任务那边的放行窗口是什么状态，顺手回显出来：排查“为什么昨晚没删/为什么删了”时，
                    // 只看这一次调用的参数是不够的
                    var scheduledAllowance = BlobGcAllowanceGate.EvaluateConfig(
                        this.configuration?.GetTolerant<BlobGcConfig>(
                            BlobGcHostedService.ConfigSectionPath,
                            this.logger),
                        DateTimeOffset.UtcNow);

                    var result = await this.blobGarbageCollector.CollectAsync(
                        dryRun,
                        allowEmptyReferenceSet,
                        this.HttpContext.RequestAborted);

                    blobsSection = new
                    {
                        supported = true,
                        totalBlobs = result.TotalBlobs,
                        referencedBlobs = result.ReferencedBlobs,
                        orphanBlobs = result.OrphanBlobs,
                        deletedBlobs = result.DeletedBlobs,
                        deletedBytes = result.DeletedBytes,
                        errors = result.Errors,
                        recordsScanned = result.RecordsScanned,
                        recordsScannedReported = ReferenceScanReporting.IsReported(result.RecordsScanned),
                        recordsScannedNote = ReferenceScanReporting.Describe(result.RecordsScanned),
                        recordsUnreadable = result.RecordsUnreadable,
                        referenceSetComplete = result.ReferenceSetComplete,
                        scheduledAllowance = new
                        {
                            permitted = scheduledAllowance.Permitted,
                            reason = scheduledAllowance.Reason,
                            until = scheduledAllowance.Until,
                        },
                    };
                }
                catch (UntrustedReferenceSetException ex)
                {
                    // 引用集不可信是保护性拒绝，不是 500：把“缺了几条、怎么修”一起带回去
                    blobsSection = new
                    {
                        supported = true,
                        error = SafeErrorText.Sanitize(ex.Message),
                        reason = ex.Reason.ToString(),
                        recordsScanned = ex.RecordsScanned,
                        recordsScannedReported = ReferenceScanReporting.IsReported(ex.RecordsScanned),
                        recordsScannedNote = ReferenceScanReporting.Describe(ex.RecordsScanned),
                        recordsUnreadable = ex.RecordsUnreadable,
                        unreadableErrors = ex.Errors,
                        hint = ex.Reason == UntrustedReferenceSetReason.PartialRead
                            ? "先修好坏文件或把它们移出 content 目录再重试；确认要带着残缺引用集继续，才走 allowEmptyReferenceSet=true + confirmToken"
                            : "确认连的是对的库之后，再带 allowEmptyReferenceSet=true 重试",
                    };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this.logger.LogError(ex, "Failed to collect orphan blobs in maintenance endpoint");
                    blobsSection = new { supported = true, error = SafeErrorText.Sanitize(ex.Message) };
                }
            }
        }

        return this.Ok(new
        {
            target = normalized,
            dryRun,
            rawData = rawDataSection,
            blobs = blobsSection,
        });
    }

    /// <summary>
    /// 破坏性运维动作的统一确认闸：三个入口（RawData 清理 / 索引裁剪 / 合并清理）共用.
    /// </summary>
    /// <remarks>
    /// <para>规则只有一条：<c>dryRun=false</c> 一律先换令牌再执行。以前只有
    /// <c>allowEmptyReferenceSet</c> 要令牌，结果是"最危险的开关有闸，普通的真删没有闸"——
    /// 同一个运维脚本里两个相邻调用，一个要两步、一个一步就删，反而容易让人以为后者也受保护。</para>
    /// <para>令牌绑定 <paramref name="scope"/>：scope 里编码了"删什么 + 删多少"，
    /// 换 target / 改 days / 改 max 都会对不上，必须重新换。令牌一次性有效，用错范围也会被销毁。</para>
    /// </remarks>
    /// <param name="dryRun">是否只统计不删除；为 true 时直接放行.</param>
    /// <param name="scope">本次删除的确认范围（见 <see cref="MaintenanceConfirmScopes"/>）.</param>
    /// <param name="confirmToken">调用方带回的令牌；为空时签发一个并返回 428.</param>
    /// <param name="danger">这次删除会造成什么后果，写进 428 的 error 让人看清再决定.</param>
    /// <returns>需要拦截时返回 428 / 400 / 500；放行时返回 null.</returns>
    private IActionResult? EnforceDestructiveConfirmation(
        bool dryRun,
        string scope,
        string? confirmToken,
        string danger)
    {
        if (dryRun)
        {
            return null;
        }

        if (this.confirmationStore == null)
        {
            return this.StatusCode(500, new
            {
                error = "确认令牌服务未注册，dryRun=false 不可用（改用命令行入口）",
                scope,
            });
        }

        if (string.IsNullOrWhiteSpace(confirmToken))
        {
            var issued = this.confirmationStore.Issue(scope);
            this.logger.LogWarning(
                "Destructive maintenance call without confirm token (scope={Scope}); issued one",
                scope);

            return this.StatusCode(428, new
            {
                confirmationRequired = true,
                error = $"{danger}，需要二次确认",
                confirmToken = issued,
                expiresInSeconds = (int)this.confirmationStore.Lifetime.TotalSeconds,
                scope,
                hint = "用完全相同的参数再调用一次并带上 confirmToken；令牌一次性有效，参数或 target 变了需重新获取",
            });
        }

        if (!this.confirmationStore.TryConsume(confirmToken, scope, out var tokenError))
        {
            return this.BadRequest(new
            {
                error = tokenError,
                scope,
            });
        }

        return null;
    }

    /// <summary>
    /// 启动爬虫.
    /// </summary>
    /// <returns>操作结果；请求体里的字段覆盖配置文件，没写的字段沿用配置文件.</returns>
    [HttpPost("control/start")]
    [LoopbackOnly]
    public async Task<IActionResult> StartCrawler()
    {
        try
        {
            // 配置基线：请求体没写到的字段一律从这里取。
            // 以前这里是 [FromBody] 整份替换 —— body 发 {} 就等于超时 30s、深度 3、并发 10，
            // 配置页里改的值全被代码默认值盖掉，页面按钮（SignalR）与接口两条入口跑出两套参数。
            AdvancedCrawlConfiguration baseline;
            if (this.configService is not null)
            {
                baseline = CrawlRunConfigurationFactory.FromAppConfig(this.configService.GetCurrentConfig().CrawlerConfig);
            }
            else
            {
                // 没注册配置服务的宿主：只能退化成代码默认值，但至少 seedUrls 之外的字段仍有确定来源
                baseline = new AdvancedCrawlConfiguration();
            }

            var requestJson = await this.ReadRequestBodyAsync().ConfigureAwait(false);
            var binding = CrawlRunRequestBinder.Combine(baseline, requestJson);
            var config = binding.Config;

            if (config.SeedUrls.Count == 0)
            {
                return this.StatusCode(
                    StatusCodes.Status400BadRequest,
                    new
                    {
                        error = "还没有起始网址：先打开「配置」→「种子网址」填写至少一个网址并保存，或在本请求体里带 seedUrls。",
                        level = "user",
                    });
            }

            await this.crawlerEngine.StartAsync(config);

            // 能力缺失不拦启动，但每次启动都把“缺什么、怎么装”带回去
            return this.Ok(new
            {
                message = "已启动",
                acceptedSeeds = this.crawlerEngine.LastSeedAcceptedCount,
                seedHint = this.crawlerEngine.LastSeedAcceptedCount == 0
                    ? "已启动，但 0 个起始网址被接受：它们要么本轮页数预算已满，要么被判成重复 URL（同一轮内同一地址只入队一次）。"
                    : null,
                warnings = this.capabilityProbe.Probe(forceRefresh: true).Warnings,
                requestOverrides = new
                {
                    applied = binding.AppliedKeys,
                    ignored = binding.IgnoredKeys,
                    note = "请求体没写到的字段沿用配置文件；ignored 里的键写了也不生效（存储方式/连接串/输出目录由配置与启动参数决定，或键名拼错了）。",
                },
                effective = new
                {
                    timeoutSeconds = config.TimeoutSeconds,
                    maxDepth = config.MaxDepth,
                    maxConcurrentTasks = config.MaxConcurrentTasks,
                    maxPages = config.MaxPages,
                    requestDelayMs = config.RequestDelay.TotalMilliseconds,
                    seedCount = config.SeedUrls.Count,
                    retryBudget = BuildRetryBudget(config),
                },
                configAudit = new
                {
                    applied = RunConfigAudit.Applied,
                    ignored = RunConfigAudit.Ignored,
                    partiallyApplied = RunConfigAudit.PartiallyApplied,
                    note = RunConfigAudit.Note,
                },
            });
        }
        catch (ArgumentException ex)
        {
            // 种子 URL 不合法或请求体不是 JSON 对象：请求本身有错，400 + level:"user"（以前会 200 "started successfully" 再在队列里烂掉）
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to start crawler");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to start crawler");
        }
    }

    /// <summary>
    /// 读原始请求体.
    /// </summary>
    /// <returns>请求体文本；没有请求体时返回空串.</returns>
    /// <remarks>
    /// 不用 <c>[FromBody]</c> 绑定的原因：绑成对象之后就分不清「没给这个字段」和「给了字段的默认值」，
    /// 而这正是第 102 项的成因（body 给 {} 被当成 timeoutSeconds=30）。
    /// </remarks>
    private async Task<string> ReadRequestBodyAsync()
    {
        this.Request.EnableBuffering();
        using var reader = new StreamReader(
            this.Request.Body,
            System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true);
        var raw = await reader.ReadToEndAsync().ConfigureAwait(false);
        this.Request.Body.Position = 0;
        return raw;
    }

    /// <summary>
    /// 算本轮的重试预算，并把两层的账分开报出来.
    /// </summary>
    /// <param name="config">本轮运行配置.</param>
    /// <returns>重试预算说明对象.</returns>
    /// <remarks>
    /// 同一个 URL 的请求数由两层重试叠乘：下载器内部重试（<c>RetryPolicy.maxRetries</c>）
    /// 与调度器重投（同一个值）。给 <c>worstCaseAttemptsPerUrl</c> 就是为了让"配 3 到底打几次"
    /// 能一眼算出来，而不是去翻两个项目的代码。设 0 时两层都不重试，站点只会看到 1 次。
    /// </remarks>
    private static object BuildRetryBudget(AdvancedCrawlConfiguration config)
    {
        // 没表态时两层各自的默认值都是 3（CrawlRequest.MaxRetries 与 AntiBot:retryPolicy 的默认值）
        var perLayer = config.RetryPolicy?.MaxRetries ?? 3;
        return new
        {
            maxRetries = config.RetryPolicy?.MaxRetries,
            downloaderRetriesPerUrl = perLayer,
            schedulerRetriesPerUrl = perLayer,
            worstCaseAttemptsPerUrl = (perLayer + 1) * (perLayer + 1),
            note = "同一个 URL 的请求数 = （1+下载器内部重试）×（1+调度器重投）。设 0 表示只打一次；"
                + "两层各用一份预算，逐层相乘而不是相加。",
        };
    }

    /// <summary>
    /// 停止爬虫.
    /// </summary>
    /// <returns>操作结果.</returns>
    [HttpPost("control/stop")]
    [LoopbackOnly]
    public async Task<IActionResult> StopCrawler()
    {
        try
        {
            await this.crawlerEngine.StopAsync();
            return this.Ok(new { message = "已停止" });
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to stop crawler");
        }
    }

    /// <summary>
    /// 添加种子URL.
    /// </summary>
    /// <param name="urls">要添加的种子URL列表.</param>
    /// <returns>操作结果.</returns>
    [HttpPost("control/add-seeds")]
    [LoopbackOnly]
    public async Task<IActionResult> AddSeedUrls([FromBody] List<string> urls)
    {
        try
        {
            await this.crawlerEngine.AddSeedUrlsAsync(urls);
            return this.Ok(new { message = "起始网址已加入" });
        }
        catch (ArgumentException ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to add seed URLs");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to add seed URLs");
        }
    }

    /// <summary>
    /// 删除URL.
    /// </summary>
    /// <param name="url">要删除的URL.</param>
    /// <returns>操作结果.</returns>
    [HttpDelete("urls/{url}")]
    [LoopbackOnly]
    public async Task<IActionResult> DeleteUrl(string url)
    {
        try
        {
            var success = await this.storageProvider.DeleteAsync(url);
            if (!success)
            {
                return this.NotFound();
            }

            return this.Ok(new { message = "已删除" });
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to delete URL");
        }
    }

    /// <summary>
    /// 获取错误统计信息.
    /// </summary>
    /// <returns>错误统计信息.</returns>
    [HttpGet("errors/statistics")]
    public async Task<IActionResult> GetErrorStatistics()
    {
        try
        {
            var notReady = this.StorageNotReady();
            if (notReady != null)
            {
                return notReady;
            }

            // 真数据：存储层按 IsSuccess 统计并 group by StatusCode
            // 但存储本身坏掉时（磁盘满、目录被拒写）这里会抛。若整体 500，
            // "存储失败"这件事就因存储失败而完全不可见。所以历史计数降级并按 0 返回，
            // 运行期账本照常返回 —— 但降级只认"存储读不动"这一类。
            //
            // 第 78 项之前这里是 catch (Exception)：空引用、参数非法这类代码缺陷
            // 也会被说成"存储历史不可读（磁盘/权限类故障）"，排障者拿着这句去查磁盘，
            // 真相却在代码里。现在只降级 StorageReadFailure 认定的异常，其余冒泡 → 500。
            CrawlErrorSummary? summary = null;
            var historyAvailable = true;
            string? historyNote = null;
            string? storageState = null;
            int? storageRetryAfterSeconds = null;
            try
            {
                summary = await this.storageProvider.GetErrorSummaryAsync();
            }
            catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
            {
                // 复用 503 的同一个工厂：部分降级与整体降级对同一现场给出同一组字段，
                // 面板不需要为"200 带降级标记"再写一套判断。
                var partial = StorageUnavailablePayload.ForReadFailure(
                    ErrorResponses.ResolveTraceId(this.HttpContext),
                    ex);
                historyAvailable = false;
                historyNote = partial.Error;
                storageState = partial.StorageState;
                storageRetryAfterSeconds = partial.RetryAfterSeconds;
                this.logger.LogWarning(
                    ex,
                    "Error statistics: 存储历史不可读，本响应只含运行期账本（memory 口径）；retryable={Retryable}",
                    partial.Retryable);
            }

            var byType = summary == null
                ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                : summary.Distribution.ToDictionary(b => b.ErrorType, b => b.Count, StringComparer.OrdinalIgnoreCase);

            // 上面那组数只覆盖**落库**的记录。下载失败、解析失败这类终局失败根本不会落库，
            // 所以反爬拦截真的发生了、页面上 antiBotErrors 也可能一直是 0。
            // 这里把运行期死信账本单独一段列出来，不和历史计数相加：
            // 两者口径不同（已落库记录 vs 本进程死信），混成一个数等于新的假数据。
            var runtimeCounts = this.failureLedger?.GetCounts();
            var deferredCounts = this.failureLedger?.GetDeferredCounts();
            var deferredAge = this.failureLedger?.CountDeferredByAge() ?? (Live: 0, Stale: 0);
            var rateLimitWaits = this.rateLimitWaitRegistry?.Snapshot();

            // 超时分三个阶段计数：TimeoutHeader（等响应头）、TimeoutBody（读正文卡住），
            // 以及分不出阶段的旧记录 Timeout。对外汇总口径 TimeoutErrors 仍是三者之和，
            // 历史页与外部消费者不用改；细分两个键用来回答"到底该调超时还是查服务端"。
            var timeoutHistory = GetCount(byType, "Timeout")
                + GetCount(byType, "TimeoutHeader")
                + GetCount(byType, "TimeoutBody");

            var runtime = runtimeCounts == null
                ? null
                : new
                {
                    Ledger = "runtime-deadletter",
                    Since = this.failureLedger!.SinceUtc,
                    Total = runtimeCounts.Values.Sum(),
                    ShellOnly = GetCount(runtimeCounts, "ContentInsufficient"),
                    Network = GetCount(runtimeCounts, "Network"),

                    // 第 148 项：熔断跳过从 Network 里拆出来。它一次请求都没发出去，
                    // 算进网络错误等于让排障者去查一个根本没参与的东西。
                    CircuitOpen = GetCount(runtimeCounts, "CircuitOpen"),

                    // 而"最后被熔断拦下"的条数单独报：这些 URL 的失败原因按上一次真实请求记，
                    // 不报这个数就没人知道"为什么这条 DNS 失败会在第 4 次才落死信"
                    CircuitOpenFinal = this.failureLedger.CircuitOpenFinalTotal,
                    Dns = GetCount(runtimeCounts, "DnsError"),
                    Connect = GetCount(runtimeCounts, "ConnectError"),
                    Tls = GetCount(runtimeCounts, "TlsError"),
                    AntiBot = GetCount(runtimeCounts, "AntiBot"),
                    RateLimited = GetCount(runtimeCounts, "RateLimited"),
                    Timeout = GetCount(runtimeCounts, "Timeout")
                        + GetCount(runtimeCounts, "TimeoutHeader")
                        + GetCount(runtimeCounts, "TimeoutBody"),
                    TimeoutHeader = GetCount(runtimeCounts, "TimeoutHeader"),
                    TimeoutBody = GetCount(runtimeCounts, "TimeoutBody"),
                    Http = GetCount(runtimeCounts, "Http"),
                    Parse = GetCount(runtimeCounts, "Parse"),
                    Storage = GetCount(runtimeCounts, "Storage"),
                    Unknown = GetCount(runtimeCounts, "Unknown"),
                    Recent = this.failureLedger.GetRecent(10),
                    DeferredTotal = this.failureLedger.DeferredTotal,
                    DeferredByType = deferredCounts,
                    DeferredRecent = this.failureLedger.GetDeferredRecent(10),

                    // 重投是件有时限的事：超过 TTL 的样本不再算"当前在重投"，只留在累计里。
                    // 没有这两个数，一条重投成功了的 URL 会永远挂在 deferredRecent 里假装还在等。
                    DeferredTtlSeconds = (int)this.failureLedger.DeferredTtl.TotalSeconds,
                    DeferredLive = deferredAge.Live,
                    DeferredStale = deferredAge.Stale,

                    // 队列只留最近 20 条，被挤掉的必须单独报，否则"最近 20 条"看起来像"总共 20 次"
                    DeferredDropped = this.failureLedger.DeferredDroppedTotal,

                    // 429 后的整域冷却：在等哪个域名、还要等几秒
                    RateLimitedWaiting = rateLimitWaits,
                    RateLimitedWaitingCount = rateLimitWaits?.Count ?? 0,

                    Note = "本进程本轮进了死信的终局失败（不落库，故不在上面的历史计数里）；"
                        + "circuitOpen 是本地熔断已开、请求一次都没发出去的那部分（不是网络故障，站点没被访问）；"
                        + "circuitOpenFinal 是终局那一跳被熔断拦下的条数，这些 URL 的失败类型仍按上一次真实请求记；"
                        + "deferred 是已重投、尚未终局的那部分，它们既不算成功也不算失败；"
                        + $"deferredLive/deferredStale 按 TTL（{this.failureLedger.DeferredTtl.TotalSeconds:0}s）切分，"
                        + "rateLimitedWaiting 是还在冷却中的域名与剩余秒数",
                };

            var errorStats = new
            {
                TotalProcessed = summary?.TotalProcessed ?? 0,
                TotalErrors = summary?.TotalErrors ?? 0,
                ShellOnlyPages = GetCount(byType, "ContentInsufficient"),
                NetworkErrors = GetCount(byType, "Network"),

                // 第 148 项：熔断跳过单列。落库侧基本恒为 0（终局失败从不落库），
                // 键留在这里是为了让"历史 + 本轮"合并口径在任何一侧都认得这个类型，
                // 不至于因为少一个键就把它算成 Unknown。
                CircuitOpenErrors = GetCount(byType, "CircuitOpen"),

                // 三种"根本没连上"从 Network 里拆出来：处置分别是查域名、查端口/服务、查证书，
                // NetworkErrors 仍是合计口径（历史数据只有这个笼统类型），细分键用来回答"该改哪里"
                DnsErrors = GetCount(byType, "DnsError"),
                ConnectErrors = GetCount(byType, "ConnectError"),
                TlsErrors = GetCount(byType, "TlsError"),
                AntiBotErrors = GetCount(byType, "AntiBot"),
                RateLimitedErrors = GetCount(byType, "RateLimited"),
                TimeoutErrors = timeoutHistory,
                HeaderTimeoutErrors = GetCount(byType, "TimeoutHeader"),
                BodyTimeoutErrors = GetCount(byType, "TimeoutBody"),
                HttpErrors = GetCount(byType, "Http"),
                ParseErrors = GetCount(byType, "Parse"),
                OtherErrors = GetCount(byType, "Unknown"),
                ErrorRate = summary?.ErrorRate ?? 0,
                HistoryAvailable = historyAvailable,
                HistoryNote = historyNote,
                StorageState = storageState,
                StorageRetryAfterSeconds = storageRetryAfterSeconds,
                Runtime = runtime,
                Timestamp = DateTime.UtcNow,
            };

            return this.Ok(errorStats);
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get error statistics");
        }
    }

    /// <summary>
    /// 获取字段选择器的命中率诊断（进程内计数，重启归零）.
    /// </summary>
    /// <param name="top">最多返回多少条规则（默认 20）.</param>
    /// <returns>诊断快照.</returns>
    /// <remarks>
    /// 回答的是"自适应选择器到底顶不顶用"：<c>exact</c> 高说明 XPath 还准；
    /// <c>lastGood</c>/<c>adaptive</c> 高说明站点已改版、靠指纹续命（该改 XPath 了）；
    /// <c>misses</c> 高说明这条规则基本废了，抽下来的字段是空的。
    /// 与 <c>/diagnostics/shell</c> 同口径：不查存储、不走 503 闸门。
    /// </remarks>
    [HttpGet("diagnostics/selectors")]
    public IActionResult GetSelectorDiagnostics([FromQuery] int top = 20)
    {
        return this.Ok(this.BuildSelectorDiagnosticsPayload(top));
    }

    /// <summary>
    /// 清空选择器命中统计（改完 XPath 重新观测前调用）.
    /// </summary>
    /// <returns>清空后的空快照.</returns>
    [HttpPost("diagnostics/selectors/reset")]
    [LoopbackOnly]
    public IActionResult ResetSelectorDiagnostics()
    {
        this.selectorDiagnostics?.Reset();
        this.logger.LogInformation("Selector hit diagnostics reset");
        return this.Ok(this.BuildSelectorDiagnosticsPayload(20));
    }

    /// <summary>
    /// 组装选择器诊断响应.
    /// </summary>
    /// <param name="top">最多返回多少条规则.</param>
    /// <returns>响应体.</returns>
    private object BuildSelectorDiagnosticsPayload(int top)
    {
        var snapshot = this.selectorDiagnostics?.Snapshot(top) ?? new SelectorHitSnapshot();

        return new
        {
            Enabled = this.selectorDiagnostics != null,
            snapshot.Attempts,
            snapshot.Exact,
            snapshot.LastGood,
            snapshot.Adaptive,
            snapshot.Misses,
            snapshot.Errors,
            snapshot.Suspects,
            snapshot.HitRate,
            snapshot.ExactRate,
            snapshot.AdaptiveRescueRate,
            snapshot.RuleCount,
            snapshot.RuleHostCount,
            snapshot.DroppedEntries,
            snapshot.Rules,
            // 连续未命中达阈值的规则：首页横幅据此提示"站点可能改版"
            snapshot.StructureAlertCount,
            snapshot.StructureAlertHostCount,
            snapshot.StructureAlerts,
            StructureChanged = snapshot.StructureAlertCount > 0,
            Hint = snapshot.Attempts == 0
                ? "暂无样本。选择器抽取默认关闭：crawlerConfig:Parsing:SelectorExtraction:enabled=true 且有 rules 才会记录"
                : snapshot.StructureAlertCount > 0
                    ? $"有 {snapshot.StructureAlertCount} 条规则连续 {SelectorHitDiagnostics.StructureAlertMinConsecutiveMisses} 页未命中：站点可能改版，按 structureAlerts 去改选择器"
                    : snapshot.Suspects > 0
                        ? $"有 {snapshot.Suspects} 次自愈命中被判为不可信（结构像、内容不像），已按未命中处理：改选择器；字段形态本就变化大时再关 validateRescuedText"
                        : snapshot.AdaptiveRescueRate >= 0.3
                        ? "自适应救回率偏高：站点结构已经变了，靠指纹在续命，建议按 rules 明细去改 XPath"
                        : "命中率正常：exact 占多数时说明选择器仍然准确",
            Timestamp = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// 获取薄正文按域名的诊断（进程内计数，重启归零）.
    /// </summary>
    /// <param name="top">最多返回多少个域名（默认 20）.</param>
    /// <returns>诊断快照.</returns>
    /// <remarks>
    /// 与 <c>/diagnostics/shell</c> 的分工：壳页看下载侧可见文字（该不该去渲染），
    /// 这里看解析侧正文（够不够像一篇文章）。列表页、登录墙、错误页都属于后者而不像前者。
    /// 同样不查存储、不走 503 闸门。
    /// </remarks>
    [HttpGet("diagnostics/thin")]
    public IActionResult GetThinContentDiagnostics([FromQuery] int top = 20)
    {
        return this.Ok(this.BuildThinContentDiagnosticsPayload(top));
    }

    /// <summary>
    /// 清空薄正文诊断计数（改完 minContentLength 重新观测前调用）.
    /// </summary>
    /// <returns>清空后的空快照.</returns>
    [HttpPost("diagnostics/thin/reset")]
    [LoopbackOnly]
    public IActionResult ResetThinContentDiagnostics()
    {
        this.thinContentDiagnostics?.Reset();
        this.logger.LogInformation("Thin content diagnostics reset");
        return this.Ok(this.BuildThinContentDiagnosticsPayload(20));
    }

    /// <summary>
    /// 组装薄正文诊断响应.
    /// </summary>
    /// <param name="top">最多返回多少个域名.</param>
    /// <returns>响应体.</returns>
    private object BuildThinContentDiagnosticsPayload(int top)
    {
        var snapshot = this.thinContentDiagnostics?.Snapshot(top) ?? new ThinContentDiagnosticsSnapshot();

        return new
        {
            Enabled = this.thinContentDiagnostics != null,
            MinContentLength = this.minContentLength,
            snapshot.Total,
            snapshot.HostCount,
            snapshot.DroppedHosts,
            snapshot.MinContentChars,
            snapshot.Hosts,
            Hint = this.minContentLength <= 0
                ? "minContentLength 未配置（0 = 不判）。crawlerConfig:DataProcessing:minContentLength 设成正数才会记录"
                : snapshot.HostCount == 0
                    ? $"暂无薄正文（阈值 {this.minContentLength} 字符）"
                    : "某个域名长期占多数 = 该站本来就这么薄（列表型站点，别动全局阈值）；只有个别页短 = 页面本身异常",
            Timestamp = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// 获取壳页按域名的诊断（进程内计数，重启归零）.
    /// </summary>
    /// <param name="top">最多返回多少个域名（默认 20）.</param>
    /// <returns>诊断快照.</returns>
    [HttpGet("diagnostics/shell")]
    public IActionResult GetShellDiagnostics([FromQuery] int top = 20)
    {
        // 不查存储、也不走 StorageNotReady 闸门：这份数据全部来自兜底下载器的内存计数，
        // 存储正卡在建表时它照样可用——而那一刻恰恰是最需要看"这个站到底是不是壳"的时候。
        return this.Ok(this.BuildShellDiagnosticsPayload(top));
    }

    /// <summary>
    /// 清空壳页诊断计数（改完阈值重新观测前调用）.
    /// </summary>
    /// <returns>清空后的空快照.</returns>
    [HttpPost("diagnostics/shell/reset")]
    [LoopbackOnly]
    public IActionResult ResetShellDiagnostics()
    {
        this.shellDiagnostics?.Reset();
        this.logger.LogInformation("Shell page diagnostics reset");
        return this.Ok(this.BuildShellDiagnosticsPayload(20));
    }

    /// <summary>
    /// 组装壳页诊断响应.
    /// </summary>
    /// <param name="top">最多返回多少个域名.</param>
    /// <returns>响应体.</returns>
    private object BuildShellDiagnosticsPayload(int top)
    {
        var snapshot = this.shellDiagnostics?.Snapshot(top) ?? new ShellPageDiagnosticsSnapshot();

        return new
        {
            Enabled = this.shellDiagnostics != null,
            snapshot.Total,
            snapshot.HostCount,
            snapshot.DroppedHosts,
            snapshot.Hosts,
            Hint = snapshot.HostCount == 0
                ? "暂无壳页。怀疑漏判时可调大 crawlerConfig:Headless:minVisibleTextLength，让更多页面走浏览器后再复查"
                : "lastVisibleTextChars 远低于 minVisibleTextLength = 真壳；接近阈值 = 导航文字够、正文靠 JS，按站点上调阈值",
            Timestamp = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// 读 <c>crawlerConfig:DataProcessing:minContentLength</c>（0 = 不判）.
    /// </summary>
    /// <param name="configuration">应用配置.</param>
    /// <returns>阈值.</returns>
    private static int ReadMinContentLength(IConfiguration? configuration)
    {
        var raw = configuration?.GetSection("crawlerConfig:DataProcessing")["minContentLength"];
        return int.TryParse(raw, out var value) && value > 0 ? value : 0;
    }

    /// <summary>
    /// 获取会话 Cookie 的只读快照（按主机分组，**不含 Cookie 值**）.
    /// </summary>
    /// <returns>快照.</returns>
    [HttpGet("session/cookies")]
    public async Task<IActionResult> GetSessionCookies()
    {
        if (this.antiBotEvasionService == null)
        {
            return this.Ok(new { enabled = false, hint = "反爬规避服务未注册，Cookie 会话不可用" });
        }

        var snapshot = await this.antiBotEvasionService.GetCookieSnapshotAsync();

        // 只回名字与过期时间：调试"登录态还在不在"不需要值，回显值等于给监控页开个泄密口子
        return this.Ok(snapshot);
    }

    /// <summary>
    /// 把当前 Cookie 立刻落盘（改完配置看不到文件时用）.
    /// </summary>
    /// <returns>落盘后的快照.</returns>
    [HttpPost("session/cookies/save")]
    [LoopbackOnly]
    public async Task<IActionResult> SaveSessionCookies()
    {
        if (this.antiBotEvasionService == null)
        {
            return this.StatusCode(503, new { error = "反爬规避服务未注册" });
        }

        await this.antiBotEvasionService.SaveCookiesAsync();
        return this.Ok(await this.antiBotEvasionService.GetCookieSnapshotAsync());
    }

    /// <summary>
    /// 清空会话 Cookie（可只清一个主机）.
    /// </summary>
    /// <param name="host">主机名；留空清空全部.</param>
    /// <returns>清理结果.</returns>
    [HttpDelete("session/cookies")]
    [LoopbackOnly]
    public async Task<IActionResult> ClearSessionCookies([FromQuery] string? host = null)
    {
        if (this.antiBotEvasionService == null)
        {
            return this.StatusCode(503, new { error = "反爬规避服务未注册" });
        }

        var remainingHosts = await this.antiBotEvasionService.ClearCookiesAsync(host);
        this.logger.LogInformation("Session cookies cleared (host: {Host}, remaining hosts: {Remaining})", host ?? "all", remainingHosts);
        return this.Ok(new { success = true, remainingHosts, snapshot = await this.antiBotEvasionService.GetCookieSnapshotAsync() });
    }

    /// <summary>
    /// 获取代理池状态（地址、成败计数、平均延迟、是否被禁用）.
    /// </summary>
    /// <returns>代理池快照.</returns>
    [HttpGet("proxies")]
    public IActionResult GetProxies()
    {
        // 与 diagnostics/shell 同理：全在内存里，不查存储，也不走 StorageNotReady 闸门。
        // "代理到底有没有在生效"必须在存储建表卡住的那一刻也能答。
        return this.Ok(this.BuildProxyPayload());
    }

    /// <summary>
    /// 探测所有代理（拿配置里的 testUrl，或显式传一个）.
    /// </summary>
    /// <param name="testUrl">探测 URL；留空则用 <c>crawlerConfig:Proxy:testUrl</c>.</param>
    /// <param name="timeoutSeconds">单个代理超时（秒），默认取配置.</param>
    /// <returns>探测结果与最新代理池快照.</returns>
    [HttpPost("proxies/test")]
    [LoopbackOnly]
    public async Task<IActionResult> TestProxies(
        [FromQuery] string? testUrl = null,
        [FromQuery] int timeoutSeconds = 0)
    {
        if (this.proxyManager == null)
        {
            return this.StatusCode(503, new { error = "代理管理器未注册" });
        }

        var proxies = this.proxyManager.GetAllProxies();
        if (proxies.Count == 0)
        {
            return this.BadRequest(new
            {
                error = "没有可探测的代理",
                hint = "先设 crawlerConfig:Proxy:enabled=true 并在 proxyUrls 里填地址",
            });
        }

        var url = string.IsNullOrWhiteSpace(testUrl)
            ? this.configuration?["crawlerConfig:Proxy:testUrl"]?.Trim()
            : testUrl.Trim();

        if (string.IsNullOrEmpty(url))
        {
            return this.BadRequest(new
            {
                error = "没有探测 URL",
                hint = "传 ?testUrl=http://... 或设 crawlerConfig:Proxy:testUrl；刻意不内置默认值（默认 google 在国内永远失败，会把好代理判成坏的）",
            });
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var probeUri)
            || (probeUri.Scheme != Uri.UriSchemeHttp && probeUri.Scheme != Uri.UriSchemeHttps))
        {
            return this.BadRequest(new { error = "testUrl 必须是绝对的 http/https 地址", testUrl = url });
        }

        var timeout = timeoutSeconds > 0
            ? Math.Clamp(timeoutSeconds, 1, 120)
            : (int.TryParse(this.configuration?["crawlerConfig:Proxy:testTimeoutSeconds"], out var configured) && configured > 0
                ? Math.Clamp(configured, 1, 120)
                : 8);

        // 手工探测走巡检同一条路：不是抓取，所以不记 SuccessCount/FailCount；
        // 探测成功的已禁用代理会就地复活（否则"测着是好的、抓取还是不用它"）。
        var report = await this.proxyManager.HealthCheckAsync(url, timeout);
        this.proxyHealthMonitor?.NoteReport(report);

        return this.Ok(new
        {
            success = true,
            testUrl = url,
            timeoutSeconds = timeout,
            total = report.Total,
            working = report.Working,
            revived = report.Revived,
            durationMs = Math.Round(report.DurationMs, 1),
            probes = report.Probes.Select(p => new
            {
                p.Address,
                p.Success,
                LatencyMs = Math.Round(p.LatencyMs, 1),
                p.Error,
                p.WasDisabled,
                p.Revived,

                // 迟滞的可见面：成功但没复活时，这两个数字就是"还差几轮"的答案
                p.SuccessStreak,
                p.RequiredSuccesses,
            }),
            proxies = this.BuildProxyPayload(),
        });
    }

    /// <summary>
    /// 组装代理池响应.
    /// </summary>
    /// <returns>响应体.</returns>
    private object BuildProxyPayload()
    {
        var all = this.proxyManager?.GetAllProxies() ?? [];

        return new
        {
            Enabled = this.proxyManager?.ProxyUsageEnabled ?? false,
            Strategy = this.proxyManager?.Strategy.ToString(),
            AllowDirectFallback = this.proxyManager?.AllowDirectFallback ?? false,
            Count = all.Count,
            Available = all.Count(p => p.IsEnabled),
            Proxies = all.Select(p => new
            {
                // 只回协议/主机/端口；凭据不进响应（监控页不需要它，回显等于多一个泄密口）
                Address = $"{p.Protocol}://{p.Host}:{p.Port}",
                p.Protocol,
                p.IsEnabled,
                p.SuccessCount,
                p.FailCount,
                SuccessRate = Math.Round(p.SuccessRate, 4),
                AverageLatencyMs = Math.Round(p.AverageLatencyMs, 1),
                LastLatencyMs = Math.Round(p.LastLatencyMs, 1),
                LatencySamples = p.LatencySamples,
                p.LastUsed,
                p.LastFailed,

                // 探测口径与流量口径分开：LastProbeSuccess=null 表示"从来没探测过"，
                // 不能和 false（探测过但失败）混成一个布尔
                p.LastProbeAt,
                p.LastProbeSuccess,
                p.ProbeFailCount,
                p.ReviveCount,
                p.LastProbeError,

                // 复活迟滞：已经连续成功几轮 / 这一刻要几轮才回池（越复活越难）
                p.ProbeSuccessStreak,
                p.ReviveRequiredSuccesses,
            }),
            Health = this.BuildProxyHealthPayload(),
            Supplier = this.BuildProxySupplierPayload(),
            Hint = all.Count == 0
                ? "没有代理。crawlerConfig:Proxy:enabled=true 且 proxyUrls 非空才会走代理"
                : this.proxyManager?.AllowDirectFallback == true
                    ? "代理不可用时会直连（真实出口 IP 会暴露），日志里有一条 Warning"
                    : "代理不可用时拒绝直连（fail-closed）",
            Timestamp = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// 组装供应商续期状态段.
    /// </summary>
    /// <returns>供应商状态；未注册续期器时 null.</returns>
    private object? BuildProxySupplierPayload()
    {
        var refresher = this.proxyPoolRefresher;
        if (refresher == null)
        {
            return null;
        }

        var applied = refresher.LastApplied;

        return new
        {
            refresher.Enabled,
            Url = refresher.MaskedSupplierUrl,
            refresher.IntervalMinutes,
            refresher.ApiKeyVariable,

            // 只看变量名、不看值：这里回答的是"有没有去读 Key"，不是"Key 是什么"
            ApiKeyVariableEmpty = refresher.ApiKeyVariableEmpty,
            refresher.RunCount,
            refresher.SuccessCount,
            refresher.FailureCount,
            refresher.LastAttemptAt,
            refresher.LastSuccessAt,
            refresher.LastFetchedCount,
            refresher.LastRedirects,
            refresher.LastAddresses,
            refresher.LastError,
            refresher.SkipReason,

            // 白名单本身不是秘密：回显出来才能回答"到底有没有配、配了什么"
            AllowedHosts = refresher.AllowedHosts,
            AllowlistEnforced = refresher.AllowlistEnforced,
            Applied = applied == null
                ? null
                : new
                {
                    applied.Added,
                    applied.Removed,
                    applied.Kept,
                    applied.Total,
                },
        };
    }

    /// <summary>
    /// 组装巡检状态段.
    /// </summary>
    /// <returns>巡检状态；未注册巡检器时 null.</returns>
    private object? BuildProxyHealthPayload()
    {
        var monitor = this.proxyHealthMonitor;
        if (monitor == null)
        {
            return null;
        }

        var last = monitor.LastReport;

        return new
        {
            monitor.Enabled,
            IntervalMinutes = monitor.Interval > TimeSpan.Zero ? (int)Math.Round(monitor.Interval.TotalMinutes) : 0,
            monitor.TestUrl,
            monitor.TimeoutSeconds,
            monitor.IsRunning,
            monitor.RunCount,
            monitor.LastRunAt,
            LastDurationMs = monitor.LastDurationMs.HasValue ? Math.Round(monitor.LastDurationMs.Value, 1) : (double?)null,
            monitor.NextRunAt,

            // 复活门槛（基础值）：同一个代理每复活一次门槛再 +1，封顶 5
            ReviveAfterSuccesses = this.proxyManager?.ReviveAfterSuccesses ?? 0,

            // 为什么没在巡检：空串表示"正常开着"。这一条是整套巡检里最容易被忽略的部分——
            // 巡检没开和巡检开了但每次都跳过，在日志里长得一样，在响应里必须分开
            monitor.SkipReason,
            LastReport = last == null
                ? null
                : new
                {
                    last.StartedAt,
                    DurationMs = Math.Round(last.DurationMs, 1),
                    last.TestUrl,
                    last.Total,
                    last.Working,
                    last.Revived,
                    last.StillDisabled,
                    last.PendingRevive,
                },
        };
    }

    /// <summary>
    /// 组装 /status 里的代理摘要（不含每个代理的明细）.
    /// </summary>
    /// <returns>代理摘要；未注册代理管理器时 null.</returns>
    private object? BuildProxySummary()
    {
        if (this.proxyManager == null)
        {
            return null;
        }

        return new
        {
            Enabled = this.proxyManager.ProxyUsageEnabled,
            Count = this.proxyManager.GetAllProxies().Count,
            Available = this.proxyManager.GetAvailableProxyCount(),
            Strategy = this.proxyManager.Strategy.ToString(),
            AllowDirectFallback = this.proxyManager.AllowDirectFallback,
            Health = this.BuildProxyHealthPayload(),
        };
    }

    /// <summary>
    /// 获取错误分布.
    /// </summary>
    /// <returns>错误分布.</returns>
    [HttpGet("errors/distribution")]
    public async Task<IActionResult> GetErrorDistribution()
    {
        try
        {
            var notReady = this.StorageNotReady();
            if (notReady != null)
            {
                return notReady;
            }

            var summary = await this.storageProvider.GetErrorSummaryAsync();

            var distribution = summary.Distribution
                .Select(b => new
                {
                    ErrorType = b.ErrorType,
                    b.Count,
                    Percentage = summary.TotalErrors > 0
                        ? Math.Round((double)b.Count / summary.TotalErrors * 100d, 1)
                        : 0d,
                })
                .ToList();

            return this.Ok(new
            {
                Distribution = distribution,
                summary.TotalProcessed,
                summary.TotalErrors,
                summary.ErrorRate,
                Timestamp = DateTime.UtcNow,
            });
        }
        catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
        {
            // 这两个端点确实读存储（GetErrorSummaryAsync / GetRecentAsync），第 76 项漏纳管，本项补齐
            return StorageGateResponse.FromReadFailure(this, this.logger, ex, "Failed to get error distribution");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get error distribution");
        }
    }

    /// <summary>
    /// 获取最近错误.
    /// </summary>
    /// <param name="count">要获取的错误数量.</param>
    /// <returns>最近错误.</returns>
    [HttpGet("errors/recent")]
    public async Task<IActionResult> GetRecentErrors([FromQuery] int count = 20)
    {
        try
        {
            var notReady = this.StorageNotReady();
            if (notReady != null)
            {
                return notReady;
            }

            count = Math.Clamp(count, 1, 500);

            // 只从存储取失败记录（下推到查询），不再拉一批再内存筛
            var failures = await this.storageProvider.GetRecentAsync(0, count, onlyFailures: true);

            var recentErrors = failures
                .Select((r, index) => new
                {
                    Id = index + 1,
                    Url = r.Request?.Url ?? string.Empty,
                    ErrorType = ErrorClassifier.Classify(
                        r.DownloadResult?.StatusCode ?? 0,
                        r.DownloadResult?.ErrorMessage,
                        r.DownloadResult?.ErrorType),
                    ErrorMessage = r.DownloadResult?.ErrorMessage ?? string.Empty,
                    Timestamp = r.ProcessedAt,
                    StatusCode = r.DownloadResult?.StatusCode ?? 0,
                    RetryCount = r.Request?.RetryCount ?? 0,
                })
                .ToList();

            return this.Ok(new
            {
                Errors = recentErrors,
                Total = recentErrors.Count,
                Timestamp = DateTime.UtcNow,
            });
        }
        catch (Exception ex) when (StorageReadFailure.IsReadFailure(ex))
        {
            return StorageGateResponse.FromReadFailure(this, this.logger, ex, "Failed to get recent errors");
        }
        catch (Exception ex)
        {
            return ErrorResponses.Fail(this, this.logger, ex, "Failed to get recent errors");
        }
    }

    private static int GetCount(IReadOnlyDictionary<string, int> byType, string type)
        => byType.TryGetValue(type, out var count) ? count : 0;

    /// <summary>
    /// 存储未就绪时的统一出口：503 + Retry-After，不去排队等初始化持有的锁.
    /// </summary>
    /// <returns>未就绪时返回 503 结果；就绪时返回 null，调用方继续走原逻辑.</returns>
    private IActionResult? StorageNotReady() => StorageGateResponse.Create(this, this.storageStartup);
}
