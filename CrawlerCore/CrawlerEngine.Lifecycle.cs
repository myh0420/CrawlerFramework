// <copyright file="CrawlerEngine.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore;

using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using CrawlerCore.AntiBot;
using CrawlerCore.Dedup;
using CrawlerCore.ErrorHandling;
using CrawlerCore.Metrics;
using CrawlerCore.Plugins;
using CrawlerCore.Retry;
using CrawlerCore.Robots;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Enums;
using CrawlerFramework.CrawlerEntity.Events;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using CrawlerFramework.CrawlerCore.Exceptions;
using System.Collections.Concurrent;

public partial class CrawlerEngine
{
    /// <summary>
    /// 开始爬虫（带配置）.
    /// </summary>
    /// <param name="config">高级爬取配置.</param>
    /// <param name="jobId">任务ID.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 开始新的爬取任务，使用提供的高级配置。.
    /// </remarks>
    public async Task StartAsync(AdvancedCrawlConfiguration config, string? jobId = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        // 上一轮还在跑时先停掉：否则 StartAsync(workerCount) 会因为 isRunning 直接 return，
        // 而下面的种子入队照样被调度器的"已完成"状态拒收 —— 面板上只看到"已启动、0 条"。
        // 这一步放在最前面：先停再改任何本轮状态，避免半停半起的混合态。
        if (this.CurrentStatus == CrawlerStatus.Running)
        {
            this.logger.LogWarning("开始新一轮前，先停止仍在运行的上一轮（control/start 的语义是「开新一轮」，不是「追加」）");
            await this.StopAsync().ConfigureAwait(false);
        }

        this.currentConfig = config;

        // 种子先校验，再动任何状态：非法种子必须在引擎启动之前拒掉。
        // 否则 StartAsync(workerCount) 已经跑起来了、控制器却回 400，
        // 留下一个"报错了但爬虫在跑、且零种子"的半成品状态，比直接拒绝更难收拾。
        var seedUrls = Validation.SeedUrlValidator.Normalize(config.SeedUrls);

        // 新一轮从零开始记：账本是"这一轮有多少条进了死信"，
        // 跨轮累加会让面板上的数字永远比这一轮的实际失败多
        this.failureLedger?.Reset();

        // 限速冷却登记同样按轮清零：上一轮的"还要等 N 秒"对新一轮毫无意义，
        // 留着只会让面板显示一个根本不存在的等待
        this.rateLimitWaits?.Reset();

        // 下载器手里是 DI 自建的那份配置（类型默认值），和这里的请求体不是同一个对象：
        // 不同步的话，请求体里 respectRobotsTxt=false 只关掉了引擎这层，下载器仍会去抓 robots.txt
        if (this.downloader is IRobotsPolicySink robotsSink)
        {
            robotsSink.RespectRobotsTxt = config.RespectRobotsTxt;
            this.logger.LogInformation("robots.txt 校验：{State}", config.RespectRobotsTxt ? "开启" : "关闭（不再请求 robots.txt）");
        }

        // 去重参数按站点解析一次，别在每页上重复匹配规则；配置里写错的值在这一步收成警告
        this.dedupPolicyResolver = new DedupPolicyResolver(config.DataCleaningSettings);
        foreach (var warning in this.dedupPolicyResolver.Warnings)
        {
            this.logger.LogWarning("Dedup config: {Warning}", warning);
        }

        if (this.dedupPolicyResolver.RuleCount > 0)
        {
            this.logger.LogInformation("Dedup: {Count} host rule(s) loaded", this.dedupPolicyResolver.RuleCount);
        }

        // 请求体里的运行范围限制必须下发到调度器，否则"我设了限制"只是自我安慰：
        // 这三个字段原来都是死配置 —— 每域名并发在 appsettings 里另有真身，
        // 页数上限引擎侧根本没有判据，域名白名单只在 DI 启动时载入过一次。
        this.scheduler.ApplyUrlFilter(config.AllowedDomains ?? [], config.BlockedPatterns ?? []);

        // 请求体不带这个字段就是 int 的默认 0。以前无条件下发，而门控把 <=0 当 1 处理
        // （SimpleDomainDelayManager.SetDefaultMaxConcurrency），于是"请求里不写并发"
        // 等于"把 appsettings 配的值压成 1"——AdvancedCrawlConfiguration 的注释写着
        // "小于等于 0 表示沿用 appsettings 的现值"，行为恰好相反，而且没有任何日志。
        // 只有 >0 才下发，0 才真的等于"没表态、沿用"。
        if (config.PerDomainMaxConcurrency > 0)
        {
            this.scheduler.SetPerDomainConcurrency(config.PerDomainMaxConcurrency);
        }

        this.scheduler.SetMaxPages(config.MaxPages);

        // requestDelay 以前只在站点 robots.txt 声明了 Crawl-delay 时才参与"取大"（见 ApplyRobotsCrawlDelay），
        // 站点没声明就等于完全没限速 —— 配置写着 500ms、行为上是背靠背地打。
        // 接到域名门控的默认间隔上，才是这个字段字面上的意思；只收紧不放松。
        this.scheduler.SetDefaultRequestDelay(config.RequestDelay);

        // 请求体有 30 多个字段，只有一部分真的参与运行；把"没生效的那些"一次说清，
        // 免得下一个"为什么我配了没用"的疑问又要靠读代码回答
        this.logger.LogInformation(
            "本轮生效 {Applied} 项（{AppliedList}）；{Ignored} 项只认 appsettings：{IgnoredList}；{Partial} 项子字段仍只认 appsettings：{PartialList}",
            RunConfigAudit.Applied.Length,
            string.Join('/', RunConfigAudit.Applied),
            RunConfigAudit.Ignored.Length,
            string.Join('/', RunConfigAudit.Ignored),
            RunConfigAudit.PartiallyApplied.Length,
            string.Join('/', RunConfigAudit.PartiallyApplied));

        // 请求体里的 timeoutSeconds 也是死配置：真正生效的是 DI 建 HttpClient 时读的 appsettings 值，
        // 而 HttpClient.Timeout 发出第一个请求之后就不能再改。下发给下载器，由它给每次请求套取消预算。
        if (this.downloader is IRequestTimeoutSink timeoutSink)
        {
            int timeoutSeconds = Math.Clamp(config.TimeoutSeconds > 0 ? config.TimeoutSeconds : 30, 1, 300);
            timeoutSink.RequestTimeout = TimeSpan.FromSeconds(timeoutSeconds);
            this.logger.LogInformation(
                "本轮请求超时：{Seconds}s（响应头等待与正文单次读的上限；客户端自身 timeout 仍兜底，先到点的生效）",
                timeoutSeconds);
        }

        // 请求体里的 followRedirects 以前没有任何消费点：AllowAutoRedirect 写死在 handler 上，
        // 写 false 也照样自动跟。现在跟随由下载器自己做，开关才真的能关。
        if (this.downloader is IFollowRedirectSink redirectSink)
        {
            redirectSink.FollowRedirects = config.FollowRedirects;
            this.logger.LogInformation(
                "本轮重定向跟随：{State}",
                config.FollowRedirects
                    ? "跟随（跳数上限见 redirectPolicy.maxRedirects，默认 5；跨主机按 redirectPolicy.crossHostRedirects，默认只记日志；拒绝 https→http 降级）"
                    : "不跟随（遇到 3xx 直接按确定失败记录，附 Location，不重试）");
        }

        // redirectPolicy 以前根本不存在：跳转链只判协议与 https→http 降级，换主机只写一条日志。
        // allowedDomains 管的是"哪些 URL 能进队列"，管不到"站内页 302 到站外"。
        // 三种跨主机态度默认 Follow（历史行为），限制必须显式打开，否则会打断"正文在 CDN 子域"的站点
        if (this.downloader is IRedirectPolicySink redirectPolicySink)
        {
            var redirectPolicy = config.RedirectPolicy;
            redirectPolicySink.ApplyRedirectPolicy(new RunRedirectOptions(
                redirectPolicy?.CrossHostRedirects,
                redirectPolicy?.AllowedRedirectHosts ?? [],
                redirectPolicy?.MaxRedirects));

            if (!string.IsNullOrWhiteSpace(redirectPolicy?.CrossHostRedirects))
            {
                this.logger.LogInformation(
                    "本轮跨主机跳转策略：{Policy}（请求体 redirectPolicy.crossHostRedirects）",
                    redirectPolicy.CrossHostRedirects);
            }
        }
        else if (!string.IsNullOrWhiteSpace(config.RedirectPolicy?.CrossHostRedirects)
            || config.RedirectPolicy?.MaxRedirects is not null)
        {
            // 下载器不实现 IRedirectPolicySink 时整块策略会被静默跳过：本项 E2E 第一次跑，
            // 装饰器漏实现这个接口，站点照样被跨主机打到，日志里一行都没有
            this.logger.LogWarning(
                "下载器 {Type} 不接收重定向策略（未实现 IRedirectPolicySink），本轮 redirectPolicy 不生效",
                this.downloader?.GetType().Name ?? "null");
        }

        // enableAntiBotDetection 以前只从 appsettings 的 AntiBot:EnableDetection 读：
        // 请求体写 true 不会开始检测，写 false 也关不掉已配好的检测。
        // 字段改可空之后，"没表态"沿用当前值，"明确写"才生效
        if (this.downloader is IAntiBotDetectionSink antiBotSink)
        {
            antiBotSink.ApplyAntiBotDetection(new RunAntiBotOptions(config.EnableAntiBotDetection));

            if (config.EnableAntiBotDetection is bool antiBot)
            {
                this.logger.LogInformation(
                    "本轮反爬检测：{State}（请求体 enableAntiBotDetection={Value}）",
                    antiBot ? "开启" : "关闭",
                    antiBot);
            }
        }
        else if (config.EnableAntiBotDetection is not null)
        {
            this.logger.LogWarning(
                "下载器 {Type} 不接收反爬检测设置（未实现 IAntiBotDetectionSink），本轮 enableAntiBotDetection 不生效",
                this.downloader?.GetType().Name ?? "null");
        }

        // proxySettings 以前唯一的消费点是下载器构造函数（DI 启动时那份 appsettings），
        // 请求体里的 enabled / proxyUrls / rotationStrategy 全都没有出口。
        // enabled 可空：没写就沿用当前设置，别把运维配好的代理悄悄关掉
        if (this.downloader is IProxyConfigSink proxySink)
        {
            var proxySettings = config.ProxySettings;
            var proxyCount = proxySink.ApplyProxyConfig(new RunProxyOptions(
                proxySettings?.Enabled,
                proxySettings?.ProxyUrls ?? [],
                proxySettings?.RotationStrategy ?? ProxyRotationStrategy.RoundRobin));

            if (proxySettings?.Enabled == true)
            {
                this.logger.LogInformation(
                    "本轮代理：{Count} 个地址，策略 {Strategy}（来自请求体 proxySettings）",
                    proxyCount,
                    proxySettings.RotationStrategy);
            }
            else if (proxySettings?.Enabled == false)
            {
                this.logger.LogInformation("本轮代理：关闭（请求体 proxySettings.enabled=false，直接出网）");
            }

            // 巡检间隔是后台任务的事，读的是 appsettings；请求体这个值本轮不参与，明说出来
            if (proxySettings is { ProxyTestIntervalMinutes: > 0 and not 30 })
            {
                this.logger.LogInformation(
                    "proxySettings.proxyTestIntervalMinutes={Minutes} 本轮不生效：代理巡检间隔只从 appsettings 的 crawlerConfig:Proxy:testIntervalMinutes 读取。"
                    + "该值改在 appsettings 里可热生效，最迟 30 秒后按新周期排程（不必重启进程）",
                    proxySettings.ProxyTestIntervalMinutes);
            }
        }

        // enableJavascript / javascriptWaitForSelectors / javascriptTimeoutSeconds 三个字段
        // 以前只存在于请求体和审计表的 Ignored 里：改请求体不生效，真正决定渲染的是 DI 那份 HeadlessOptions。
        // enableJavascript 可空：没写就沿用当前策略，别把运维配好的兜底渲染悄悄关掉
        if (this.downloader is IHeadlessRenderSink headlessSink)
        {
            var selectors = config.JavascriptWaitForSelectors ?? [];
            var jsSeconds = config.JavascriptTimeoutSeconds;
            headlessSink.ApplyHeadlessOptions(new RunHeadlessOptions(
                config.EnableJavascript,
                selectors,
                jsSeconds));

            if (config.EnableJavascript == false)
            {
                this.logger.LogInformation("本轮 JS 渲染：关闭（请求体 enableJavascript=false，壳页按 shell-only 记账，不起浏览器）");
            }
            else if (config.EnableJavascript == true)
            {
                this.logger.LogInformation(
                    "本轮 JS 渲染：允许（导航上限 {Seconds}s，等待 {Count} 个选择器）",
                    jsSeconds > 0 ? jsSeconds : 30,
                    selectors.Length);
            }
            else if (selectors.Length > 0 || jsSeconds > 0)
            {
                // 没表态但给了子字段：子字段照样生效，只有"要不要渲染"沿用
                this.logger.LogInformation(
                    "本轮 JS 渲染：沿用（选择器 {Count} 个，导航上限 {Seconds}s 来自请求体）",
                    selectors.Length,
                    jsSeconds);
            }
        }

        // includeRawData / enableCompression 以前只存在于请求体与审计表的 Ignored 里：
        // 真正决定行为的是 DI 时的 DownloadsConfig.IncludeRawData 与下载器里写死的 Accept-Encoding。
        // 两个字段都可空：没表态就沿用当前值，别让一次 start 顺手关掉运维配好的原始字节保留或压缩协商
        if (this.downloader is IDownloadPolicySink downloadPolicySink)
        {
            downloadPolicySink.ApplyDownloadPolicy(new RunDownloadPolicyOptions(
                config.IncludeRawData,
                config.EnableCompression));

            if (config.IncludeRawData is bool includeRaw)
            {
                this.logger.LogInformation(
                    "本轮原始字节：{Policy}（请求体 includeRawData={Value}）",
                    includeRaw ? "保留" : "不保留",
                    includeRaw);
            }

            if (config.EnableCompression is bool compression)
            {
                this.logger.LogInformation(
                    "本轮压缩协商：{Policy}（请求体 enableCompression={Value}）",
                    compression ? "声明 gzip/deflate/br" : "声明 identity",
                    compression);
            }
        }

        // retryPolicy 以前只有 MaxRetries 有消费者，而它读的是 DI 时那份 config：
        // 请求体写"这一轮只打一次"完全无效。退避三参数（InitialDelay / BackoffMultiplier /
        // MaxDelay）更彻底 —— RetryPolicy 里摆着 1s / 2.0 / 5min，但没有任何代码读过它们，
        // 真实等待来自 ErrorHandlingService 里写死的"错误类型基数 × 1.5^n，60 秒封顶"。
        // retryableStatusCodes 第 85 项接上：请求体 → 配置 → 黑名单 三段回落
        var retryPolicy = config.RetryPolicy;
        this.runRetryableStatusCodes = retryPolicy?.RetryableStatusCodes is { Length: > 0 } codes ? codes : null;

        // 调度器重投预算与下载器内部重试同源。以前这里只接了下载器：
        // request.MaxRetries 只有构造默认 3，配置写 0 时下载器不内部重试、
        // 调度器照样把同一页重投 3 次，站点看到 4 次请求。
        this.scheduler.ApplyRetryPolicy(retryPolicy?.MaxRetries);

        if (this.downloader is IRetryPolicySink retrySink)
        {
            var policy = retryPolicy;
            var backoff = policy is null
                ? null
                : new RetryBackoff(policy.InitialDelay, policy.BackoffMultiplier, policy.MaxDelay);

            retrySink.ApplyRetryPolicy(new RunRetryOptions(policy?.MaxRetries, backoff, retryPolicy?.RetryableStatusCodes));

            if (policy?.MaxRetries is int maxRetries)
            {
                // 两层的账分开报：下载器内部重试与调度器重投各用一份预算，
                // 最坏情况下同一个 URL 的请求数 = (1+maxRetries) × (1+maxRetries)。
                this.logger.LogInformation(
                    "本轮重试上限：每个 URL 下载器内部 {Inner} 次、调度器重投 {Outer} 次（都取 retryPolicy.maxRetries）",
                    maxRetries,
                    maxRetries);
            }

            if (retryPolicy?.RetryableStatusCodes is { Length: > 0 } explicitCodes)
            {
                this.logger.LogInformation(
                    "本轮可重试状态码：按白名单判定（{Codes}），白名单之外的 4xx 不再重试",
                    string.Join('/', explicitCodes));
            }
        }

        // 使用配置中的并发任务数，或默认值
        int workerCount = config.MaxConcurrentTasks > 0 ? config.MaxConcurrentTasks : 5;
        await this.StartAsync(workerCount, jobId);

        // 请求体里的 seedUrls 以前完全没人读：走 API 必须再调一次 control/add-seeds，
        // 只调 start 的调用方（脚本、SDK）会得到"启动成功、零页被抓"。
        // 放在 StartAsync 之后入队：调度器与工作线程就绪后加种子，才有 worker 立刻接活。
        // seedUrls 已在方法入口校验并规整过（去空白、去重、拒非 http 或相对地址）。
        if (seedUrls.Count > 0)
        {
            this.logger.LogInformation("本轮随启动入队 {Count} 条种子 URL（来自请求体 seedUrls）", seedUrls.Count);
            await this.AddSeedUrlsAsync(seedUrls).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 开始爬虫.
    /// </summary>
    /// <param name="workerCount">并发任务数.</param>
    /// <param name="jobId">任务ID.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 开始新的爬取任务，使用提供的并发任务数。.
    /// </remarks>
    public async Task StartAsync(int workerCount = 5, string? jobId = null)
    {
        // 与 StopAsync 互斥：否则停止可以插进初始化中途（存储已关、工作线程后建），
        // 两个启动也可能各建一套工作线程。
        await this.lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.disposed || this.componentsReleased)
            {
                throw new ObjectDisposedException(nameof(CrawlerEngine));
            }

            if (this.isRunning)
            {
                this.logger.LogWarning("Crawler is already running.");
                return;
            }

            try
            {
                this.isRunning = true;
                this.currentJobId = jobId ?? Guid.NewGuid().ToString();
                this.startTime = DateTime.UtcNow;
                this.CurrentStatus = CrawlerStatus.Running;

                // 去重是"单轮"语义：上一轮登记过的指纹不能带到这一轮，
                // 否则同一个站点第二次跑会整站被判成重复、正文全空
                this.duplicateTracker.Reset();
                this.duplicatesByGroup.Clear();

                // 调度器的 URL 状态同样是"单轮"语义：上一轮抓过的种子在 _urlStates 里是 Done/Failed，
                // 新一轮 AddUrlAsync 会被直接拒收 → "已启动、零条入队"。以前只清了去重那一半，
                // 同一进程里"停止 → 再开始"必然踩到。
                this.scheduler.ResetRunState();

                // 初始化组件必须先于写状态：存储未初始化时连接尚未打开，
                // 先写状态会得到 "Connection must be valid and open"（MySQL 实测）
                await this.InitializeComponentsAsync();

                // 保存初始爬取状态
                await this.SaveInitialCrawlStateAsync();

                // 启动工作线程
                // 上限就是这次要求的并发数：自适应只能在 [1, workerCount] 之间伸缩。
                // 不这么绑的话，"配置 2 个并发"在队列堆积时会被扩到 CPU×4，
                // 而线程池缩到 1 之后又没有任何机制长回来。
                int effectiveWorkerCount = Math.Max(this.minWorkerCount, workerCount);
                this.maxWorkerCount = effectiveWorkerCount;
                this.cancellationTokenSource = new CancellationTokenSource();

                // 第 129 项：把本轮令牌交给真正会长时间阻塞的两处退避等待。
                // 不加接口参数、走"运行态注入"，未注入时（单测 / 控制台入口）行为与升级前逐字一致。
                // 两处都要给：退避等待一半在下载器内循环，另一半在重试策略内部，只改一处仍然停不下来。
                if (this.downloader is IRunCancellationSink cancelSink)
                {
                    cancelSink.ApplyRunCancellationToken(this.cancellationTokenSource.Token);
                }

                this.retryStrategy?.ApplyRunCancellationToken(this.cancellationTokenSource.Token);
                Volatile.Write(ref this.targetWorkerCount, effectiveWorkerCount);
                this.logger.LogInformation(
                    "工作线程池上限：{Max}（本次要求的并发数；自适应扩容不会越过该值）",
                    effectiveWorkerCount);
                for (int i = 0; i < effectiveWorkerCount; i++)
                {
                    this.workerTasks.Add(this.WorkerLoopAsync(Interlocked.Increment(ref this.nextWorkerId), this.cancellationTokenSource.Token));
                }

                // 启动线程池监控任务
                this.threadMonitoringTask = Task.Run(() => this.MonitorAndAdjustThreadPoolAsync(this.cancellationTokenSource.Token));

                // 初始化统计信息并启动更新任务
                this.currentStatistics = new CrawlStatistics();
                this.statisticsUpdateTask = Task.Run(() => this.UpdateStatisticsPeriodicallyAsync(this.cancellationTokenSource.Token));

                this.logger.LogInformation("Crawler started with {WorkerCount} workers. Job ID: {JobId}", workerCount, this.currentJobId);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to start crawler");
                this.CurrentStatus = CrawlerStatus.Error;
                this.isRunning = false;
                throw;
            }
        }
        finally
        {
            this.lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 停止爬虫.
    /// </summary>
    /// <param name="saveState">是否保存最终状态.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 停止当前运行的爬取任务，可选是否保存最终状态。.
    /// </remarks>
    public async Task StopAsync(bool saveState = true)
    {
        // 与 StartAsync 互斥：启动进行到一半时来的停止请求会在这里排队，
        // 等启动真正完成后再停，不会出现"存储已关、工作线程才建出来"。
        await this.lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!this.isRunning)
            {
                this.logger.LogWarning("Crawler is not running.");
                return;
            }

            await this.StopCoreAsync(saveState).ConfigureAwait(false);
        }
        finally
        {
            this.lifecycleGate.Release();
        }
    }

    /// <summary>
    /// 停止流程本体。调用方必须先持有 <see cref="lifecycleGate"/>，
    /// 否则 <see cref="DisposeAsync"/> 与 <see cref="StopAsync"/> 会互相等待对方释放。
    /// </summary>
    /// <param name="saveState">是否保存最终状态.</param>
    /// <returns>任务完成时的任务.</returns>
    private async Task StopCoreAsync(bool saveState)
    {
        try
        {
            this.isStopping = true;
            this.CurrentStatus = CrawlerStatus.Stopping;
            this.logger.LogInformation("Stopping crawler...");

            // 取消所有工作线程
            this.cancellationTokenSource?.Cancel();

            // 等待所有工作线程完成
            if (this.workerTasks.Count > 0)
            {
                await Task.WhenAll(this.workerTasks.Select(t => Task.WhenAny(t, Task.Delay(30000))));

                var stuckWorkers = this.workerTasks.Count(t => !t.IsCompleted);
                if (stuckWorkers > 0)
                {
                    this.logger.LogWarning(
                        "{StuckCount}/{TotalCount} workers did not exit within 30s; components will be shut down anyway",
                        stuckWorkers,
                        this.workerTasks.Count);
                }
            }

            // 第 129 项：本轮结束后置回 None。留着已取消的令牌会有隐患 ——
            // 下一轮 Start 之前若还有零星下载（例如停止后手动加种子触发的即时抓取），
            // 它们会读到"上一轮的取消信号"，把正常请求当成中断。
            if (this.downloader is IRunCancellationSink resetSink)
            {
                resetSink.ApplyRunCancellationToken(CancellationToken.None);
            }

            this.retryStrategy?.ApplyRunCancellationToken(CancellationToken.None);

            // 统计任务必须先退出：它会在后台写存储，若拖到 ShutdownComponentsAsync 之后仍在跑，
            // 就会在已释放的连接上写数据（实测 MySQL 报 "Connection must be valid and open"）
            if (this.statisticsUpdateTask != null)
            {
                try
                {
                    await Task.WhenAny(this.statisticsUpdateTask, Task.Delay(5000));
                }
                catch (Exception ex)
                {
                    this.logger.LogDebug(ex, "Statistics task ended with exception during stop");
                }
            }

            // 保存最终状态
            if (saveState)
            {
                try
                {
                    await this.PersistStatisticsAsync();
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to persist final statistics");
                }

                await this.SaveFinalCrawlStateAsync();
            }

            // 关闭组件
            await this.ShutdownComponentsAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error stopping crawler");
            this.CurrentStatus = CrawlerStatus.Error;
        }
        finally
        {
            this.isRunning = false;
            this.isStopping = false;
            this.CurrentStatus = CrawlerStatus.Idle;
            this.workerTasks.Clear();
            this.cancellationTokenSource?.Dispose();
            this.cancellationTokenSource = null;
            this.logger.LogInformation("Crawler stopped");
        }
    }

    /// <summary>
    /// 释放所有资源.
    /// </summary>
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 异步释放所有资源：先停爬让工作线程收尾，再释放组件.
    /// </summary>
    /// <returns>释放完成的任务.</returns>
    /// <remarks>
    /// 同步 Dispose 会直接取消令牌并释放信号量，正在执行的请求可能拿到已释放对象；
    /// 容器或 using await 场景应优先走这里。
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        // 整个释放过程持有生命周期锁：既不会和进行中的启动/停止交叉，
        // 也不会出现"先判 isRunning 为假、随后启动把组件又用起来"。
        await this.lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.disposed)
            {
                return;
            }

            try
            {
                if (this.isRunning)
                {
                    await this.StopCoreAsync(saveState: true).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "停止爬虫时发生异常，继续释放资源");
            }

            // 优先异步释放实现了 IAsyncDisposable 的组件（存储、下载器等）
            await DisposeComponentAsync(this.storage).ConfigureAwait(false);
            await DisposeComponentAsync(this.downloader).ConfigureAwait(false);
            await DisposeComponentAsync(this.scheduler).ConfigureAwait(false);
            await DisposeComponentAsync(this.parser).ConfigureAwait(false);

            // 已异步释放过的组件不再走同步 Dispose，避免同一个存储被释放两次
            this.componentsReleased = true;
        }
        finally
        {
            this.lifecycleGate.Release();
        }

        this.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 释放单个组件，异步接口优先于同步接口.
    /// </summary>
    /// <param name="component">待释放的组件.</param>
    /// <returns>释放完成的任务.</returns>
    private static async ValueTask DisposeComponentAsync(object? component)
    {
        if (component is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (component is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <summary>
    /// 释放所有资源.
    /// </summary>
    /// <param name="disposing">是否释放托管资源.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (this.disposed)
        {
            return;
        }

        if (disposing)
        {
            this.pauseSemaphore?.Dispose();
            this.cancellationTokenSource?.Dispose();

            // DisposeAsync 已经按 IAsyncDisposable 释放过组件，这里不能再来一遍
            if (!this.componentsReleased)
            {
                (this.scheduler as IDisposable)?.Dispose();
                (this.downloader as IDisposable)?.Dispose();
                (this.parser as IDisposable)?.Dispose();
                (this.storage as IDisposable)?.Dispose();
                (this.metadataStore as IDisposable)?.Dispose();
                (this.antiBotService as IDisposable)?.Dispose();
                (this.retryStrategy as IDisposable)?.Dispose();
                (this.robotsTxtParser as IDisposable)?.Dispose();
            }

            this.lifecycleGate.Dispose();
        }

        this.disposed = true;
    }

    /// <summary>
    /// 初始化组件.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 初始化所有必要的组件，包括调度器、下载器、解析器、存储和其他服务。.
    /// </remarks>
    private async Task InitializeComponentsAsync()
    {
        try
        {
            // 初始化各个组件
            await this.scheduler.InitializeAsync();
            await this.downloader.InitializeAsync();
            await this.parser.InitializeAsync();
            await this.storage.InitializeAsync();

            // 元数据存储若不是同一个实例（外部自行注入），也必须初始化，否则连接未打开就写状态
            if (this.metadataStore != null && !ReferenceEquals(this.metadataStore, this.storage))
            {
                await ((this.metadataStore as ICrawlerComponent)?.InitializeAsync() ?? Task.CompletedTask);
            }

            // 初始化其他组件
            if (this.robotsTxtParser != null)
            {
                await this.robotsTxtParser.InitializeAsync();
            }

            if (this.antiBotService != null)
            {
                await this.antiBotService.InitializeAsync();
            }

            if (this.retryStrategy != null)
            {
                await ((this.retryStrategy as ICrawlerComponent)?.InitializeAsync() ?? Task.CompletedTask);
            }

            // 加载插件
            if (this.pluginLoader != null)
            {
                // 使用配置中的插件目录，如果没有配置则使用默认目录
                string pluginsDirectory = this.currentConfig?.PluginsDirectory ?? Path.Combine(AppContext.BaseDirectory, "Plugins");
                var loadedPlugins = await this.pluginLoader.LoadPluginsAsync(pluginsDirectory);
                this.logger.LogInformation("Loaded {PluginCount} plugins from directory: {PluginsDirectory}", loadedPlugins.Count(), pluginsDirectory);

                // 将插件按类型分类存储
                foreach (var plugin in loadedPlugins)
                {
                    if (!this.pluginsByType.TryGetValue(plugin.PluginType, out List<IPlugin>? value))
                    {
                        value = [];
                        this.pluginsByType[plugin.PluginType] = value;
                    }

                    value.Add(plugin);
                    this.logger.LogInformation("Added plugin '{Name}' (v{Version}) of type {Type}", plugin.PluginName, plugin.Version, plugin.PluginType);

                    // 预创建插件实例并初始化，确保生命周期管理完整
                    try
                    {
                        var instance = (ICrawlerComponent)Activator.CreateInstance(plugin.EntryPointType) !;
                        await instance.InitializeAsync();
                        this.pluginInstanceCache[plugin.EntryPointType] = instance;
                        this.logger.LogInformation("Initialized plugin instance for '{Name}'", plugin.PluginName);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Failed to initialize plugin instance for '{Name}'", plugin.PluginName);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error initializing components");
            throw;
        }
    }

    /// <summary>
    /// 关闭组件.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 关闭所有初始化的组件，释放资源。.
    /// </remarks>
    private async Task ShutdownComponentsAsync()
    {
        try
        {
            // 卸载插件
            if (this.pluginLoader != null)
            {
                await this.pluginLoader.UnloadAllPluginsAsync();
                this.logger.LogInformation("Unloaded all plugins");
            }

            // 关闭并清理缓存中的插件实例
            foreach (var instance in this.pluginInstanceCache.Values)
            {
                try
                {
                    await instance.ShutdownAsync();
                    this.logger.LogInformation("Shutdown cached plugin instance of type {Type}", instance.GetType().FullName);
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to shutdown cached plugin instance of type {Type}", instance.GetType().FullName);
                }
            }

            this.pluginInstanceCache.Clear();

            // 关闭各个组件 - 按相反顺序关闭
            if (this.retryStrategy != null)
            {
                await ((this.retryStrategy as ICrawlerComponent)?.ShutdownAsync() ?? Task.CompletedTask);
            }

            if (this.antiBotService != null)
            {
                await this.antiBotService.ShutdownAsync();
            }

            if (this.robotsTxtParser != null)
            {
                await this.robotsTxtParser.ShutdownAsync();
            }

            await this.storage.ShutdownAsync();
            await this.parser.ShutdownAsync();
            await this.downloader.ShutdownAsync();
            await this.scheduler.ShutdownAsync();
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error shutting down components");
        }
    }

    /// <summary>
    /// 保存初始爬取状态.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 保存当前爬取的初始状态，包括作业ID、开始时间和当前状态。.
    /// </remarks>
    private async Task SaveInitialCrawlStateAsync()
    {
        try
        {
            if (this.metadataStore != null)
            {
                var state = new CrawlState
                {
                    JobId = this.currentJobId ?? string.Empty,
                    StartTime = this.startTime,
                    Status = this.CurrentStatus,
                };
                await this.metadataStore.SaveCrawlStateAsync(state);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error saving initial crawl state");
        }
    }

    /// <summary>
    /// 保存最终爬取状态.
    /// </summary>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 保存当前爬取的最终状态，包括作业ID、开始时间、结束时间和当前状态。.
    /// </remarks>
    private async Task SaveFinalCrawlStateAsync()
    {
        try
        {
            if (this.metadataStore != null)
            {
                var state = new CrawlState
                {
                    JobId = this.currentJobId ?? string.Empty,
                    StartTime = this.startTime,
                    EndTime = DateTime.UtcNow,
                    Status = this.CurrentStatus,
                };
                await this.metadataStore.SaveCrawlStateAsync(state);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error saving final crawl state");
        }
    }
}
