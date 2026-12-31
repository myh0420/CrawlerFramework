// <copyright file="CrawlerEngine.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore;

using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using CrawlerCore.AntiBot;
using CrawlerCore.ErrorHandling;
using CrawlerCore.Metrics;
using CrawlerCore.Plugins;
using CrawlerCore.Retry;
using CrawlerCore.Robots;
using CrawlerCore.Services;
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
    /// 出队为空时的最短等待时长（毫秒）.
    /// </summary>
    private const int MinIdleWaitMs = 25;

    /// <summary>
    /// 出队为空时的最长等待时长（毫秒），连续空转按倍数退避到该值.
    /// </summary>
    private const int MaxIdleWaitMs = 250;

    /// <summary>
    /// 工作线程循环.
    /// </summary>
    /// <param name="workerId">工作线程ID.</param>
    /// <param name="cancellationToken">取消令牌，用于请求停止工作线程.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 工作线程循环，用于持续处理爬取请求。每个工作线程：.
    /// <list type="bullet">
    /// <item>从调度器获取下一个待处理的爬取请求</item>
    /// <item>处理暂停状态，等待恢复信号</item>
    /// <item>执行爬取流程：下载内容、解析内容、存储结果</item>
    /// <item>处理取消请求，安全退出线程</item>
    /// </list>
    /// </remarks>
    private async Task WorkerLoopAsync(int workerId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref this.liveWorkerCount);
        this.logger.LogInformation("Worker {WorkerId} started", workerId);

        // 退出时是否已提前占用了缩容名额（占用时已在 TryReserveWorkerExit 中扣减存活数）
        bool exitSlotConsumed = false;

        // 空转等待时长：出队成功即复位，连续空转按倍数退避
        var idleWaitMs = MinIdleWaitMs;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (this.CurrentStatus == CrawlerStatus.Paused)
                {
                    try
                    {
                        // 等待恢复信号或取消
                        if (await this.pauseSemaphore.WaitAsync(100, cancellationToken))
                        {
                            this.pauseSemaphore.Release(); // 立即释放，保持运行状态
                            continue;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                // 获取下一个请求
                var request = await this.scheduler.GetNextAsync();
                if (request == null)
                {
                    // 队列为空：只有在存活线程数高于目标数时才退出，避免空闲轮询反复抢名额
                    if (this.TryReserveWorkerExit())
                    {
                        exitSlotConsumed = true;
                        this.logger.LogInformation("Worker {WorkerId} exiting as part of thread reduction", workerId);
                        break;
                    }

                    // 出队返回空有两种原因：真的没活了，或整批 URL 都在域名冷却期。
                    // 原来固定睡 500ms，后一种情况下域名只冷却 100ms 也要白等 500ms，
                    // 单域名吞吐被硬压到 ~2 页/秒。改成短等待 + 退避：先 25ms，连续空转翻倍到 250ms 封顶。
                    await Task.Delay(idleWaitMs, cancellationToken);
                    idleWaitMs = Math.Min(idleWaitMs * 2, MaxIdleWaitMs);
                    continue;
                }

                idleWaitMs = MinIdleWaitMs;

                // 设置取消令牌
                request.CancellationToken = cancellationToken;

                // 处理请求
                Interlocked.Increment(ref this.inFlightRequests);
                try
                {
                    await this.ProcessRequestAsync(request, cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref this.inFlightRequests);
                }
            }
        }
        catch (OperationCanceledException)
        {
            this.logger.LogInformation("Worker {WorkerId} was canceled", workerId);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error in worker {WorkerId}", workerId);
        }
        finally
        {
            if (!exitSlotConsumed)
            {
                Interlocked.Decrement(ref this.liveWorkerCount);
            }

            this.logger.LogInformation("Worker {WorkerId} stopped", workerId);
        }
    }

    /// <summary>
    /// 尝试为当前线程占用一个缩容名额.
    /// </summary>
    /// <returns>true 表示可以退出，且存活线程数已扣减；false 表示仍需继续工作.</returns>
    /// <remarks>
    /// 用 CAS 把"判断存活数大于目标数"和"扣减存活数"合成一步，避免多个空闲线程同时判断通过、
    /// 一次性退出过多线程。
    /// </remarks>
    private bool TryReserveWorkerExit()
    {
        while (true)
        {
            int live = Volatile.Read(ref this.liveWorkerCount);
            int target = Volatile.Read(ref this.targetWorkerCount);

            if (live <= target)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref this.liveWorkerCount, live - 1, live) == live)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 处理单个爬取请求.
    /// </summary>
    /// <param name="request">要处理的爬取请求.</param>
    /// <param name="cancellationToken">取消令牌，用于中断爬取过程.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 处理单个爬取请求的完整流程：.
    /// <list type="bullet">
    /// <item>检查请求是否为空</item>
    /// <item>检查是否超过最大爬取深度</item>
    /// <item>下载网页内容</item>
    /// <item>解析下载的内容，提取信息和新的URL</item>
    /// <item>存储解析后的结果</item>
    /// <item>将新发现的URL添加到爬取队列</item>
    /// <item>记录域名性能数据</item>
    /// <item>触发相应的事件（如URL发现、爬取完成、错误发生等）</item>
    /// </list>
    /// </remarks>
    /// <exception cref="OperationCanceledException">当爬取过程被取消时抛出.</exception>
    private async Task ProcessRequestAsync(CrawlRequest request, CancellationToken cancellationToken)
    {
        if (request == null)
        {
            return;
        }

        this.logger.LogDebug("Processing URL: {Url} (Depth: {Depth})", request.Url, request.Depth);
        var pageStartTs = Stopwatch.GetTimestamp();

        try
        {
            // 检查是否超过最大深度
            // 请求自带配置优先，没有就回落到本次运行的配置：通过 AddSeedUrlsAsync 加进来的种子
            // 一直是 Configuration=null，按原来的写法这里判断为 null 就直接跳过了"跟随链接"，
            // 表现是"加几个种子就只抓几个页面"，而且一条日志都没有
            var crawlConfig = (request.Configuration as CrawlConfiguration) ?? this.currentConfig;
            if (crawlConfig != null && request.Depth > crawlConfig.MaxDepth)
            {
                this.logger.LogDebug("URL {Url} exceeds max depth ({Depth})", request.Url, request.Depth);
                this.metrics?.RecordUrlFailed(request.Url);
                await this.scheduler.CompleteAsync(request);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 条件请求：上次成功、内容完整、且拿到过 ETag/Last-Modified 时，带上 If-None-Match / If-Modified-Since。
            // 服务端回 304 就等于"这一页没变"，后面整条 解析→去重→存储 都可以跳过。
            await this.ApplyConditionalHeadersAsync(request, crawlConfig).ConfigureAwait(false);

            // 下载阶段
            var downloadResult = await this.DownloadContentAsync(request);
            if (downloadResult == null)
            {
                this.logger.LogWarning("Failed to download {Url}", request.Url);
                this.metrics?.RecordUrlFailed(request.Url);
                await this.scheduler.FailAsync(request, "download returned no result");
                return;
            }

            // 下载失败的结果不该继续交给解析器：错误页会被当成正文入库
            if (!downloadResult.IsSuccess)
            {
                // 第 129 项：用户按了停止导致的中断不是失败。
                // 不记死信、不记错误、不记失败率，也不 FailAsync 重投 —— 用户主动停止不是站点的问题。
                // 若算进错误，一按停止就会凭空多出十几条 Network，错误统计页立刻失真
                // （这个坑在反爬"悬空条目"那批已经踩过一次）。
                if (downloadResult.IsCanceled)
                {
                    this.logger.LogInformation(
                        "本轮已按停止请求收尾，{Url} 的在途重试被中断（不计失败）",
                        request.Url);
                    return;
                }

                // "没跟随重定向"是确定结果：同一个 302 重试三次还是同一个 302，
                // 浏览器兜底也不会让它变成 200。按不可重试上报，别白打三倍流量。
                // 反爬拦截同理、而且更明显：这一支下面会立刻给整个域名上冷却，
                // 再把这条 URL 投回队列只会在冷却窗口里干等（实测：15 秒窗口内一次重试都没发生，
                // URL 既不成功、也不记失败，成了"既没成也没败"的悬空条目）。
                var antiBotBlocked = string.Equals(downloadResult.ErrorType, "AntiBot", StringComparison.OrdinalIgnoreCase);

                // 与下载器同一套判据：本轮回白名单优先，没表态才退回黑名单。
                // 两处若不同源，会出现「下载器已判定不重试、引擎又把它投回队列」的自相矛盾。
                var retryableStatusCodes = this.runRetryableStatusCodes
                    ?? this.currentConfig?.RetryPolicy?.RetryableStatusCodes;
                var retryable = !antiBotBlocked
                    && HttpStatusPolicy.IsRetryable(downloadResult.StatusCode, retryableStatusCodes)
                    && !string.Equals(downloadResult.ErrorType, "Redirect", StringComparison.OrdinalIgnoreCase);

                // 429 与反爬拦截不是"这一页运气不好"，而是整个域名在拒绝我们：
                // 交给调度器做域名级退避，否则重试队列会继续按原速率铺满同一域名。
                if (downloadResult.StatusCode == 429 ||
                    string.Equals(downloadResult.ErrorType, "AntiBot", StringComparison.OrdinalIgnoreCase))
                {
                    this.ReportDomainBlock(
                        request.Url,
                        $"HTTP {downloadResult.StatusCode} {downloadResult.ErrorMessage}".Trim(),
                        downloadResult.RetryAfterSeconds);

                    // 429 单独记一条"在等这个域名冷却多久"：调度器内部退避对面板是黑箱，
                    // 请求数不动时运维最想知道的就是"在等谁、还要等几秒"。
                    // 反爬拦截（AntiBot）走的是同一条冷却，但语义不是限速，只记 429。
                    if (downloadResult.StatusCode == 429)
                    {
                        this.rateLimitWaits?.Register(request.Url, downloadResult.RetryAfterSeconds);
                    }
                }

                this.logger.LogWarning(
                    "Download failed for {Url} with HTTP {Status} (retryable: {Retryable})",
                    request.Url,
                    downloadResult.StatusCode,
                    retryable);
                this.metrics?.RecordUrlFailed(request.Url);
                var requeued = await this.scheduler.FailAsync(
                    request,
                    $"HTTP {downloadResult.StatusCode}: {downloadResult.ErrorMessage}",
                    retryable);

                // FailAsync 返回 false = 这条 URL 进了死信（不可重试，或重试次数已用尽）。
                // 只有这种终局失败才记进"死信"一栏；重投中的另记一栏（deferred），
                // 否则一条 URL 会被记成三条、而"反爬 N 条"变成"重试了 N 次"。
                // 重投中一定要留个名字：它既不在成功里、也不在失败里，
                // 页面上就成了"处理数不动、失败数不动"的悬空条目。
                if (requeued)
                {
                    this.failureLedger?.RecordDeferred(
                        request.Url,
                        downloadResult.StatusCode,
                        downloadResult.ErrorType,
                        downloadResult.ErrorMessage);
                }
                else
                {
                    this.failureLedger?.Record(
                        request.Url,
                        downloadResult.StatusCode,
                        downloadResult.ErrorType,
                        downloadResult.ErrorMessage);
                }

                return;
            }

            // 抓成功一次就累计恢复计数，被封过的域名会随成功次数逐级放开
            this.ReportDomainSuccess(request.Url);

            // 304：内容没变。不解析、不重写存储，只把"什么时候确认过"往前推。
            // 放在解析之前是重点——304 没有正文，交给解析器只会得到一条空结果，
            // 然后被"解析失败"计数污染，或者更糟：把空内容当成新版本写进库里。
            if (downloadResult.NotModified)
            {
                await this.HandleNotModifiedAsync(request).ConfigureAwait(false);
                return;
            }

            // 记录域名性能数据用于动态调整任务优先级
            try
            {
                var domain = new Uri(request.Url).Host;
                this.scheduler.RecordDomainPerformance(domain, downloadResult.DownloadTimeMs, downloadResult.IsSuccess);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to record domain performance for {Url}", request.Url);
            }

            // 解析阶段
            var parseOutcome = await this.ParseContentAsync(downloadResult, request);
            if (parseOutcome.Result == null)
            {
                this.logger.LogWarning("Failed to parse {Url}: {Reason}", request.Url, parseOutcome.Reason);
                this.metrics?.RecordUrlFailed(request.Url);

                // 重投与否只由调度器这一处决定。解析异常自己 AddUrlAsync 再投一遍的做法已删：
                // 那条路与这里叠加，同一条 URL 会被排两遍（与第 70 项下载异常同一个病）。
                var parseRequeued = await this.scheduler.FailAsync(
                    request,
                    parseOutcome.Reason,
                    parseOutcome.Retryable);

                // 解析失败同样不落库：终局之后要让面板看得见，否则"解析 N 条失败"只活在这行日志里。
                // 重投中的另记一栏，否则它既不成功也不失败，页面上是个悬空条目。
                if (parseRequeued)
                {
                    this.failureLedger?.RecordDeferred(request.Url, 0, "Parse", parseOutcome.Reason);
                }
                else
                {
                    this.failureLedger?.Record(request.Url, 0, "Parse", parseOutcome.Reason);
                }

                return;
            }

            var parseResult = parseOutcome.Result;

            // 内容去重：在解析之后、存储之前做。放在这里是因为它要的是"这一页的内容指纹"，
// 而指纹只有下载完成后才存在；放在存储里做则要为每个后端各写一遍哈希查询。
            // 去重开关在 DataCleaningSettings 上，只有运行级配置（currentConfig）带这项，
            // 请求级配置是基类 CrawlConfiguration，拿不到清洗设置。
            this.ApplyContentDeduplication(parseResult, downloadResult);

            // 存储阶段
            var storageStartTime = Stopwatch.GetTimestamp();
            try
            {
                await this.StoreResultAsync(parseResult, request, downloadResult);
            }
            catch (Exception storageEx) when (storageEx is not OperationCanceledException)
            {
                // 存储失败原来会一路冒到最外层 catch：那里只有一句 ex.Message，
                // 既没有分类（账本里只会落到 Unknown）、也不进死信/deferred 两栏，
                // 页面上表现为"处理数不动、失败数不动"。这里给它一条和下载/解析同形的路。
                var storageRetryable = Retry.StorageFailurePolicy.IsRetryable(storageEx);
                var reason = $"storage exception: {storageEx.GetType().Name} ({Retry.StorageFailurePolicy.Describe(storageEx)})";
                this.logger.LogDebug(
                    "Storage failure left to scheduler retry policy: {Url} ({Error}, retryable: {Retryable})",
                    request.Url,
                    storageEx.GetType().Name,
                    storageRetryable);

                this.metrics?.RecordUrlFailed(request.Url);

                // 瞬时故障（句柄占用、I/O 抖动、后端超时）留着重投机会，次数由调度器预算控制；
                // 权限/路径/磁盘满这类确定性故障直接进死信 —— 重试只会白打站点、把 deferred 灌满噪声。
                var storageRequeued = await this.scheduler.FailAsync(request, reason, storageRetryable);

                if (storageRequeued)
                {
                    this.failureLedger?.RecordDeferred(request.Url, 0, "Storage", reason);
                }
                else
                {
                    this.failureLedger?.Record(request.Url, 0, "Storage", reason);
                }

                this.OnCrawlError?.Invoke(this, new CrawlErrorEventArgs
                {
                    Url = request.Url,
                    Depth = request.Depth,
                    ErrorMessage = reason,
                    Exception = storageEx,
                });

                return;
            }

            var storageDurationMs = (double)(Stopwatch.GetTimestamp() - storageStartTime) * 1000 / Stopwatch.Frequency;

            var pageTotalMs = (double)(Stopwatch.GetTimestamp() - pageStartTs) * 1000 / Stopwatch.Frequency;
            this.logger.LogDebug(
                "PAGE_TIMING {Url} dl={Download}ms parse={Parse}ms store={Store}ms total={Total}ms",
                request.Url,
                (int)downloadResult.DownloadTimeMs,
                (int)parseResult.ParseTimeMs,
                (int)storageDurationMs,
                (int)pageTotalMs);

            // 记录成功处理的URL和各个阶段的指标
            if (this.metrics != null)
            {
                try
                {
                    var domain = new Uri(request.Url).Host;
                    // 用 ContentLength（字节）而不是 Content.Length（字符）：去重会把 Content 清空，
// 按字符串长度统计会让"抓到了但判成重复"的页在指标里凭空变成 0 字节
                    var contentLength = downloadResult.ContentLength;
                    var statusCode = downloadResult.StatusCode;

                    this.metrics.RecordUrlProcessed(
                        domain,
                        statusCode,
                        contentLength,
                        downloadResult.DownloadTimeMs,
                        parseResult.ParseTimeMs,
                        storageDurationMs);

                    // 记录下载的字节数
                    this.metrics.RecordBytesDownloaded(contentLength);

                    // 记录HTTP状态码
                    this.metrics.RecordHttpStatusCode(statusCode, domain);
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record metrics for {Url}", request.Url);
                }
            }

            // 批量添加发现的链接
            if (parseResult.Links?.Count > 0 && crawlConfig != null && request.Depth < crawlConfig.MaxDepth)
            {
                var discoveredRequests = parseResult.Links.Select(url => new CrawlRequest
                {
                    Url = url,
                    Depth = request.Depth + 1,
                    Priority = request.Priority - 1, // 优先级递减

                    // 把生效中的配置传给下游请求，否则第二层开始又变成"没有配置"，
                    // 深度限制和继续跟随链接都会在下一跳断掉
                    Configuration = request.Configuration ?? this.currentConfig,
                }).ToList();

                var addedCount = await this.scheduler.AddUrlsAsync(discoveredRequests);
                this.logger.LogDebug(
                    "Discovered {TotalUrls} URLs from {SourceUrl}, added {AddedUrls} to scheduler",
                    parseResult.Links.Count,
                    request.Url,
                    addedCount);

                // 触发URL发现事件
                this.OnUrlDiscovered?.Invoke(this, new UrlDiscoveredEventArgs
                {
                    SourceUrl = request.Url,
                    DiscoveredUrls = [.. parseResult.Links],
                    AddedUrls = addedCount,
                });
            }

            // 触发爬取完成事件
            await this.scheduler.CompleteAsync(request);
            this.OnCrawlCompleted?.Invoke(this, new CrawlCompletedEventArgs
            {
                Url = request.Url,
                Depth = request.Depth,
                ContentType = parseResult.ContentType,
                ContentLength = parseResult.Content?.Length ?? 0,
                DiscoveredUrls = parseResult.DiscoveredUrls?.Count ?? 0,
            });
        }
        catch (OperationCanceledException)
        {
            this.logger.LogDebug("Request processing canceled for {Url}", request.Url);
            this.metrics?.RecordUrlFailed(request.Url);
            await this.scheduler.FailAsync(request, "request canceled");
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error processing {Url}", request.Url);

            // 记录错误
            try
            {
                var domain = new Uri(request.Url).Host;
                this.metrics?.RecordError(domain, ex.GetType().Name, ex.Message);
            }
            catch (UriFormatException)
            {
                // 如果URL格式无效，使用"unknown"作为域名
                this.metrics?.RecordError("unknown", ex.GetType().Name, ex.Message);
            }

            this.metrics?.RecordUrlFailed(request.Url);

            // 交回调度器：未超过重试上限时自动回队，避免失败即永久丢失
            await this.scheduler.FailAsync(request, ex.Message);

            // 触发爬取错误事件
            this.OnCrawlError?.Invoke(this, new CrawlErrorEventArgs
            {
                Url = request.Url,
                Depth = request.Depth,
                ErrorMessage = ex.Message,
                Exception = ex,
            });
        }
    }

    /// <summary>
    /// 给"上次抓到过"的地址补上条件请求头.
    /// </summary>
    /// <param name="request">当前请求（原地补 <see cref="CrawlRequest.AdditionalHeaders"/>）.</param>
    /// <param name="config">本次运行配置.</param>
    /// <returns>任务.</returns>
    /// <remarks>
    /// <para>
    /// 只在五个条件同时满足时才带：配置开关打开、方法为 GET、上次成功、内容没被截断、正文不算"壳"。
    /// 后两条最容易漏：一旦把"只存了前半段"或"只拿到一个空壳"的页标成 304，它就永远没有补全的机会——
    /// 而这两种页恰恰是最需要重抓的。
    /// </para>
    /// <para>
    /// 读状态失败一律退化为全量抓——条件请求是优化，不能让一次元数据读取失败把整页搞挂。
    /// </para>
    /// </remarks>
    private async Task ApplyConditionalHeadersAsync(CrawlRequest request, CrawlConfiguration? config)
    {
        if (config != null && !config.ConditionalRequests)
        {
            return;
        }

        if (request.Method != CrawlMethod.GET)
        {
            return;
        }

        // 调用方显式指定了条件头就尊重它（自定义增量抓取场景）
        if (request.AdditionalHeaders.ContainsKey("If-None-Match") ||
            request.AdditionalHeaders.ContainsKey("If-Modified-Since"))
        {
            return;
        }

        var store = this.metadataStore ?? this.storage as IMetadataStore;
        if (store == null)
        {
            return;
        }

        try
        {
            var state = await store.GetUrlStateAsync(request.Url).ConfigureAwait(false);
            if (state == null ||
                state.IsSuccess != true ||
                state.IsTruncated ||
                state.IsContentInsufficient ||
                state.StatusCode is < 200 or >= 300)
            {
                return;
            }

            var hasETag = !string.IsNullOrEmpty(state.ETag);
            var hasLastModified = !string.IsNullOrEmpty(state.LastModified);
            if (!hasETag && !hasLastModified)
            {
                return;
            }

            if (hasETag)
            {
                request.AdditionalHeaders["If-None-Match"] = state.ETag;
            }

            if (hasLastModified)
            {
                request.AdditionalHeaders["If-Modified-Since"] = state.LastModified;
            }
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "读取 URL 状态失败，本页按全量抓取处理：{Url}", request.Url);
        }
    }

    /// <summary>
    /// 处理 304（内容没变）：刷新状态时间、计数、结束这一页.
    /// </summary>
    /// <param name="request">当前请求.</param>
    /// <returns>任务.</returns>
    /// <remarks>
    /// <para>
    /// 不重写内容文件：上次那份还在盘上，重写一遍只会得到同样的字节。
    /// 也不触发 <see cref="OnCrawlCompleted"/>——那事件代表"抓到了一页内容"，304 没有内容；
    /// 消费方若按事件数统计"抓了多少页"，把 304 混进去会让数字虚高。
    /// </para>
    /// </remarks>
    private async Task HandleNotModifiedAsync(CrawlRequest request)
    {
        var total = Interlocked.Increment(ref this.notModifiedCounter);

        // 304 是"省掉一次下载"的直接证据：字节数、解析、存储三笔都省了，值得一条 Information
        this.logger.LogInformation(
            "Not modified (304): {Url} 复用上次内容（本轮累计 {Count} 页）",
            request.Url,
            total);

        var store = this.metadataStore ?? this.storage as IMetadataStore;
        if (store != null)
        {
            try
            {
                var state = await store.GetUrlStateAsync(request.Url).ConfigureAwait(false);
                if (state != null)
                {
                    // 只改"什么时候确认过"：ETag/Last-Modified 保留，下次继续带条件头
                    state.ProcessedAt = DateTime.UtcNow;
                    await store.SaveUrlStateAsync(state).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "刷新 URL 状态失败（304 后）：{Url}", request.Url);
            }
        }

        await this.scheduler.CompleteAsync(request).ConfigureAwait(false);
    }

    /// <summary>
    /// 把 robots.txt 声明的 Crawl-delay 应用到该域名的限速上.
    /// </summary>
    /// <param name="domain">域名（与调度器限速用的键一致，即 <see cref="Uri.Host"/>）.</param>
    /// <param name="url">当前 URL，用来命中 robots 缓存.</param>
    /// <remarks>
    /// 取值规则是"配置值与站点声明取大"：站点说别快过 5 秒、配置写 0 时按 5 秒走；
    /// 反过来配置 10 秒、站点说 2 秒时仍按 10 秒——用户的保守设置不该被站点声明"放宽"。
    /// </remarks>
    private void ApplyRobotsCrawlDelay(string domain, string url)
    {
        if (!(this.currentConfig?.RespectCrawlDelay ?? true) || this.robotsTxtParser == null)
        {
            return;
        }

        if (!this.robotsTxtParser.TryGetCrawlDelay(url, out var crawlDelay) || !crawlDelay.HasValue)
        {
            return;
        }

        var siteDelay = crawlDelay.Value;
        if (siteDelay <= TimeSpan.Zero)
        {
            return;
        }

        var configured = this.currentConfig?.RequestDelay ?? TimeSpan.Zero;
        var effective = siteDelay > configured ? siteDelay : configured;

        // 每域只写一次：反爬可能已经把间隔放大，这里重复写会把放大后的值打回原样
        if (!this.crawlDelayApplied.TryAdd(domain, effective))
        {
            return;
        }

        this.scheduler.SetDomainDelay(domain, effective);

        // Crawl-delay 的语义是"两次请求的最小间隔"，并发跑就一定违反：两个请求同时放行、
        // 几乎同时发出，站点侧看到的间隔接近 0。所以声明了 Crawl-delay 的域名并发收到 1。
        this.scheduler.SetDomainMaxConcurrency(domain, 1);

        this.logger.LogInformation(
            "robots.txt 声明 Crawl-delay={Site}s，域名 {Domain} 的最小请求间隔按 {Effective}s 生效、并发收到 1（配置值 {Configured}s）",
            siteDelay.TotalSeconds,
            domain,
            effective.TotalSeconds,
            configured.TotalSeconds);
    }

    /// <summary>
    /// 下载内容.
    /// </summary>
    /// <param name="request">要下载的爬取请求.</param>
    /// <returns>下载结果.</returns>
    /// <remarks>
    /// 下载指定URL的内容，包括检查robots.txt规则、防机器人检查和重试逻辑。.
    /// </remarks>
    private async Task<DownloadResult?> DownloadContentAsync(CrawlRequest request)
    {
        try
        {
            string? domain = null;
            try
            {
                domain = new Uri(request.Url).Host;
            }
            catch (UriFormatException)
            {
                domain = "invalid_url";
            }

            // 检查robots.txt规则
            // 注意：这里以前不看 RespectRobotsTxt。下载器内部那条路径看了，引擎这条没看，
            // 于是 respectRobotsTxt=false 时仍然会去抓 /robots.txt（还会因此拦 URL）——
            // 既违背配置，又多了一次本不该发生的直连请求。
            if (this.robotsTxtParser != null
                && (this.currentConfig?.RespectRobotsTxt ?? true))
            {
                if (!await this.robotsTxtParser.IsAllowedAsync(request.Url).ConfigureAwait(false))
                {
                    var robotsEx = new RobotsTxtException(request.Url, $"URL {request.Url} is disallowed by robots.txt");
                    this.logger.LogDebug("URL {Url} is disallowed by robots.txt", request.Url);

                    // 使用错误处理服务处理robots.txt禁止访问的情况
                    if (this.errorHandlingService != null)
                    {
                        return this.errorHandlingService.HandleDownloadException(request.Url, robotsEx);
                    }
                    else
                    {
                        // 回退处理
                        this.metrics?.RecordUrlFailed(domain, "robots_txt_disallowed");
                        return null;
                    }
                }

                // 允许之后再问节奏：robots 这时已经加载好，这里只是读缓存，不会再发一次请求
                this.ApplyRobotsCrawlDelay(domain, request.Url);
            }

            // 防机器人检查
            if (this.antiBotService != null && !this.antiBotService.ShouldProcess(request.Url))
            {
                this.logger.LogDebug("URL {Url} is skipped due to anti-bot rules", request.Url);
                this.metrics?.RecordUrlFailed(domain, "anti_bot_skipped");
                return null;
            }

            // 获取Downloader类型的插件，并按优先级排序（降序）
            var downloaderPlugins = this.GetPluginsByType(PluginType.Downloader)
                .Where(p => p.EntryPointType.IsAssignableTo(typeof(IDownloader)))
                .OrderByDescending(p => p.Priority)
                .ToList();

            DownloadResult? downloadResult = null;

            // 如果有下载器插件
            if (downloaderPlugins.Count != 0)
            {
                // 实现简单的链式调用：使用优先级最高的插件，如果失败则回退到下一个插件
                foreach (var plugin in downloaderPlugins)
                {
                    try
                    {
                        var pluginDownloader = await this.GetOrCreatePluginInstanceAsync<IDownloader>(plugin);
                        this.logger.LogInformation("Using plugin downloader '{Name}' (priority: {Priority}) for {Url}", plugin.PluginName, plugin.Priority, request.Url);
                        await this.scheduler.RecordDomainDispatch(domain);
                        downloadResult = await pluginDownloader.DownloadAsync(request);

                        // 如果下载成功，跳出循环
                        if (downloadResult != null && !string.IsNullOrEmpty(downloadResult.Content))
                        {
                            break;
                        }

                        this.logger.LogWarning("Plugin downloader '{Name}' returned empty content for {Url}", plugin.PluginName, request.Url);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Plugin downloader '{Name}' failed for {Url}", plugin.PluginName, request.Url);

                        // 继续尝试下一个插件
                        continue;
                    }
                }

                // 如果所有插件都失败，使用默认下载器
                if (downloadResult == null || string.IsNullOrEmpty(downloadResult.Content))
                {
                    this.logger.LogInformation("All plugin downloaders failed, using default downloader for {Url}", request.Url);
                    await this.scheduler.RecordDomainDispatch(domain);
                    downloadResult = await this.downloader.DownloadAsync(request);
                }
            }
            else
            {
                // 否则使用默认下载器
                await this.scheduler.RecordDomainDispatch(domain);
                downloadResult = await this.downloader.DownloadAsync(request);
            }

            // 记录下载结果指标
            if (downloadResult != null && this.metrics != null)
            {
                try
                {
                    var bytesDownloaded = downloadResult.Content?.Length ?? 0;
                    var statusCode = downloadResult.StatusCode;

                    // 记录下载字节数
                    this.metrics.RecordBytesDownloaded(bytesDownloaded, domain);

                    // 记录HTTP状态码
                    this.metrics.RecordHttpStatusCode(statusCode, domain);

                    // 记录下载持续时间
                    this.metrics.RecordDownloadDuration(domain, downloadResult.DownloadTimeMs);
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record download metrics for {Url}", request.Url);
                }
            }

            return downloadResult;
        }
        catch (Exception ex)
        {
            // 使用错误处理服务处理下载异常
            DownloadResult? downloadResult = null;
            if (this.errorHandlingService != null)
            {
                downloadResult = this.errorHandlingService.HandleDownloadException(request.Url, ex);
            }
            else
            {
                // 回退到传统日志记录
                this.logger.LogError(ex, "Download error for {Url}", request.Url);
            }

            // 记录下载失败指标
            try
            {
                string? host = null;
                try
                {
                    host = new Uri(request.Url).Host;
                }
                catch (UriFormatException)
                {
                    host = "invalid_url";
                }

                this.metrics?.RecordUrlFailed(host, "download_exception");
                this.metrics?.RecordError(host, ex.GetType().Name);

                // 重试决策只由调用方（ProcessRequestAsync 里的 scheduler.FailAsync）负责。
                // 这里原来还会自己 AddUrlAsync + RetryCount++ 重投一次，结果是同一个 URL 被排两遍：
                // 手动重投一份、FailAsync 重投一份，实测站点在一个窗口里收到 2 次同样的请求，
                // 而账本/dashboards 只看得见其中一条。异常这条链路现在与普通下载失败同一条路。
                this.logger.LogDebug(
                    "Download exception left to scheduler retry policy: {Url} ({Error})",
                    request.Url,
                    ex.GetType().Name);
            }
            catch (UriFormatException)
            { /* URL格式错误，不重试 */
            }

            return downloadResult;
        }
    }

    /// <summary>
    /// 解析内容.
    /// </summary>
    /// <param name="downloadResult">要解析的下载结果.</param>
    /// <param name="request">对应的爬取请求.</param>
    /// <returns>解析结果.</returns>
    /// <remarks>
    /// 解析下载的内容，提取出有用的信息。.
    /// </remarks>
    private async Task<ParseOutcome> ParseContentAsync(DownloadResult downloadResult, CrawlRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            // 获取Parser类型的插件，并按优先级排序（降序）
            var parserPlugins = this.GetPluginsByType(PluginType.Parser)
                .Where(p => p.EntryPointType.IsAssignableTo(typeof(IParser)))
                .OrderByDescending(p => p.Priority)
                .ToList();

            ParseResult? parseResult = null;

            // 如果有解析器插件
            if (parserPlugins.Count != 0)
            {
                // 实现简单的链式调用：使用优先级最高的插件，如果失败则回退到下一个插件
                foreach (var plugin in parserPlugins)
                {
                    try
                    {
                        var pluginParser = await this.GetOrCreatePluginInstanceAsync<IParser>(plugin);
                        this.logger.LogInformation("Using plugin parser '{Name}' (priority: {Priority}) for {Url}", plugin.PluginName, plugin.Priority, downloadResult.Url);
                        parseResult = await pluginParser.ParseAsync(downloadResult);

                        // 如果解析成功，跳出循环
                        if (parseResult != null)
                        {
                            break;
                        }

                        this.logger.LogWarning("Plugin parser '{Name}' returned null result for {Url}", plugin.PluginName, downloadResult.Url);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Plugin parser '{Name}' failed for {Url}", plugin.PluginName, downloadResult.Url);

                        // 继续尝试下一个插件
                        continue;
                    }
                }

                // 如果所有插件都失败，使用默认解析器
                if (parseResult == null)
                {
                    this.logger.LogInformation("All plugin parsers failed, using default parser for {Url}", downloadResult.Url);
                    parseResult = await this.parser.ParseAsync(downloadResult);
                }
            }
            else
            {
                // 否则使用默认解析器
                parseResult = await this.parser.ParseAsync(downloadResult);
            }

            // 记录解析持续时间
            stopwatch.Stop();
            if (this.metrics != null)
            {
                try
                {
                    string? domain = null;
                    try
                    {
                        domain = new Uri(request.Url).Host;
                    }
                    catch (UriFormatException)
                    {
                        domain = "invalid_url";
                    }

                    this.metrics.RecordParseDuration(domain, stopwatch.Elapsed.TotalMilliseconds, downloadResult.ContentType ?? "html");
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record parse metrics for {Url}", request.Url);
                }
            }

            return parseResult == null ? ParseOutcome.NoResult : ParseOutcome.Success(parseResult);
        }
        catch (Exception ex)
        {
            // 记录解析失败指标
            stopwatch.Stop();

            // 使用错误处理服务处理解析异常
            ParseResult? parseResult = null;
            if (this.errorHandlingService != null)
            {
                parseResult = this.errorHandlingService.HandleParseException(request.Url, ex);
            }
            else
            {
                // 回退到传统日志记录
                this.logger.LogError(ex, "Parse error for {Url}", request.Url);
            }

            try
            {
                string? domain = null;
                try
                {
                    domain = new Uri(request.Url).Host;
                }
                catch (UriFormatException)
                {
                    domain = "invalid_url";
                }

                this.metrics?.RecordUrlFailed(domain, "parse_exception");
                this.metrics?.RecordError(domain, ex.GetType().Name);
                this.metrics?.RecordParseDuration(domain, stopwatch.Elapsed.TotalMilliseconds, "error");

                // 错误处理服务可能已经给出兜底结果（例如把错误页当正文解析），那就照旧算成功
                if (parseResult != null)
                {
                    return ParseOutcome.Success(parseResult);
                }

                // 自适应重试策略仍然参与判断，但只提供"可不可以重投"这一个答案，
                // 真正放回队列的权力留给 ProcessRequestAsync 里的 scheduler.FailAsync。
                // 原来这里自己 RetryCount++ + AddUrlAsync，与 FailAsync 叠加会把同一 URL 排两遍。
                bool retryable;
                try
                {
                    retryable = this.retryStrategy == null
                        || await this.retryStrategy.ShouldRetryAsync(domain, ex, request.RetryCount);
                }
                catch (OperationCanceledException)
                {
                    // 第 129 项：停止请求打断了策略内部的退避等待。此刻整轮正在收尾，
                    // 按"不可重投"处理，让这条 URL 就地结束，而不是让异常把 worker 掀翻。
                    retryable = false;
                }

                if (retryable)
                {
                    // 记录重试尝试（真正的重投由调度器执行）
                    this.metrics?.RecordRetryAttempt(domain, ex.GetType().Name);
                }

                return new ParseOutcome(null, retryable, $"parse exception: {ex.GetType().Name}");
            }
            catch (Exception metricsEx)
            {
                this.logger.LogError(metricsEx, "Failed to record parse error metrics for {Url}", request.Url);
            }

            return new ParseOutcome(null, true, $"parse exception: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 一次解析尝试的结果：成功结果 + 「失败时该不该重投」的判断 + 失败原因.
    /// </summary>
    /// <remarks>
    /// 重投决策必须和失败现场一起带出去：解析异常发生在 <see cref="ParseContentAsync"/> 里，
    /// 而放回队列的动作在 <see cref="ProcessRequestAsync"/> 里。原来两处各投一次，
    /// 同一条 URL 会被排两遍；把判断随结果一起返回，就只剩调度器那一个决策点。
    /// </remarks>
    /// <param name="Result">解析结果，失败时为 null.</param>
    /// <param name="Retryable">失败时是否允许重投（仅 <c>Result == null</c> 时有意义）.</param>
    /// <param name="Reason">失败原因，进日志与失败账本.</param>
    private readonly record struct ParseOutcome(ParseResult? Result, bool Retryable, string Reason)
    {
        /// <summary>
        /// 解析成功.
        /// </summary>
        /// <param name="result">解析结果.</param>
        /// <returns>成功结果.</returns>
        public static ParseOutcome Success(ParseResult result) => new(result, false, string.Empty);

        /// <summary>
        /// 解析器返回空结果（没抛异常，但没给出内容）.
        /// </summary>
        public static ParseOutcome NoResult => new(null, true, "parse returned no result");
    }

    /// <summary>
    /// 上报域名封禁，交给调度器做域名级退避.
    /// </summary>
    /// <param name="url">出问题的 URL.</param>
    /// <param name="reason">封禁原因.</param>
    /// <param name="retryAfterSeconds">站点在 Retry-After 里要求的等待秒数，没有则为 null.</param>
    private void ReportDomainBlock(string url, string reason, double? retryAfterSeconds = null)
    {
        try
        {
            var domain = new Uri(url).Host;
            this.scheduler.ReportDomainBlock(domain, reason, retryAfterSeconds);
        }
        catch (Exception ex)
        {
            // 退避只是节流手段，取不到域名不能影响正常失败处理
            this.logger.LogDebug(ex, "Failed to report domain block for {Url}", url);
        }
    }

    /// <summary>
    /// 上报域名成功，用于逐级解除封禁退避.
    /// </summary>
    /// <param name="url">成功的 URL.</param>
    private void ReportDomainSuccess(string url)
    {
        try
        {
            var domain = new Uri(url).Host;
            this.scheduler.ReportDomainSuccess(domain);
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Failed to report domain success for {Url}", url);
        }
    }

    /// <summary>
    /// 按内容指纹做单轮去重：重复页保留元数据，正文与原始字节清空.
    /// </summary>
    /// <param name="parseResult">解析结果，重复时清空正文并标记来源.</param>
    /// <param name="downloadResult">下载结果，重复时清空内容与 blobs 引用.</param>
    /// <remarks>
    /// <para>三条门槛缺一不可：</para>
    /// <list type="bullet">
    /// <item>开关打开（<c>DataProcessing:removeDuplicateContent</c>，默认 true，可按站点覆盖）；</item>
    /// <item>有内容指纹（文本页现在恒有，二进制页也有，但会因下一条被排除）；</item>
    /// <item>正文长度达到该站点生效的 <c>minDuplicateChars</c>，避免错误页、跳转页这种天然同构的短页面互相抵消。</item>
    /// </list>
    /// <para>比较范围由 <c>dedupScope</c> 决定：<c>global</c>（默认）整轮共用一个指纹表，
    /// <c>host</c> 则每个站点一张表——同步转载、多语言镜像这类"跨站同文"只有在 host 范围下才不会被误判。</para>
    /// <para>只清文本：<c>Content</c> 为空的记录（图片/PDF）正文只在 blobs 里，清引用等于丢文件。</para>
    /// <para>清的是"库里那一份"，不是"下载到的那一份"——下载、解析、提取链接都照常完成，
    /// 所以去重不会让后续页面的发现链断掉，省的是存储而不是流量。这一点必须说清，否则容易
    /// 被当成"去重能省带宽"。</para>
    /// </remarks>
    private void ApplyContentDeduplication(ParseResult parseResult, DownloadResult downloadResult)
    {
        var policy = this.dedupPolicyResolver.Resolve(downloadResult.Url);
        if (!policy.Enabled)
        {
            return;
        }

        if (string.IsNullOrEmpty(downloadResult.Content))
        {
            return;
        }

        if (downloadResult.Content.Length < policy.MinChars)
        {
            return;
        }

        // 分组键：全局范围下就是指纹本身；按站点分表时把站点拼进键里。
        // 拼进键而不是"每个站点一张字典"，是为了让登记表本身保持单一结构、Reset 一次清干净。
        var group = policy.GroupByHost ? (ExtractHost(downloadResult.Url) ?? string.Empty) : "*";
        var key = policy.GroupByHost ? group + "\n" + downloadResult.ContentSha256 : downloadResult.ContentSha256;

        if (!this.duplicateTracker.TryRegister(key, downloadResult.Url ?? string.Empty, out var originalUrl))
        {
            return;
        }

        this.duplicatesByGroup.AddOrUpdate(group, 1, static (_, current) => current + 1);

        // 只把"落在库里的那一份"去掉，URL/状态码/标题/长度/指纹全部保留，
        // 否则这条记录会变成一条看不出任何信息的空壳
        downloadResult.Content = string.Empty;
        downloadResult.RawData = [];
        downloadResult.ContentFile = string.Empty;
        parseResult.TextContent = string.Empty;

        parseResult.ExtractedData ??= [];
        parseResult.ExtractedData["duplicateOf"] = originalUrl ?? string.Empty;
        if (policy.MatchedRule != null)
        {
            parseResult.ExtractedData["duplicateRule"] = policy.MatchedRule;
        }

        this.logger.LogInformation(
            "Duplicate content skipped: {Url} has the same fingerprint as {OriginalUrl} ({Bytes} bytes, scope={Scope}, minChars={MinChars})",
            downloadResult.Url,
            originalUrl,
            downloadResult.ContentLength,
            policy.GroupByHost ? "host" : "global",
            policy.MinChars);
    }

    /// <summary>
    /// 取 URL 的站点名，解析失败返回空串.
    /// </summary>
    /// <param name="url">页面 URL.</param>
    /// <returns>主机名.</returns>
    private static string? ExtractHost(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;

    /// <summary>
    /// 存储结果.
    /// </summary>
    /// <param name="parseResult">要存储的解析结果.</param>
    /// <param name="request">对应的爬取请求.</param>
    /// <param name="downloadResult">本次的下载结果，状态码/长度/内容质量由它带进存储.</param>
    /// <returns>任务完成时的任务.</returns>
    /// <remarks>
    /// 将解析结果和爬取请求存储到数据库中。.
    /// </remarks>
    private async Task StoreResultAsync(ParseResult parseResult, CrawlRequest request, DownloadResult downloadResult)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = new CrawlResult
            {
                Request = request,
                ParseResult = parseResult,
                ProcessedAt = DateTime.UtcNow,

                // 以前这里漏了 DownloadResult：CrawlResult 上它默认是 new 的空对象，
                // 于是每条落库记录都变成 StatusCode=0、IsSuccess=false、ContentLength=0，
                // 错误统计把所有成功页都算成 Network 失败，空壳标记也没法传到存储侧。
                DownloadResult = downloadResult,
            };

            // 获取Storage类型的插件，并按优先级排序（降序）
            var storagePlugins = this.GetPluginsByType(PluginType.Storage)
                .Where(p => p.EntryPointType.IsAssignableTo(typeof(IStorageProvider)))
                .OrderByDescending(p => p.Priority)
                .ToList();

            bool storageSuccess = false;

            // 如果有存储插件
            if (storagePlugins.Count != 0)
            {
                // 实现简单的链式调用：使用优先级最高的插件，如果失败则回退到下一个插件
                foreach (var plugin in storagePlugins)
                {
                    try
                    {
                        var pluginStorage = await this.GetOrCreatePluginInstanceAsync<IStorageProvider>(plugin);
                        this.logger.LogInformation("Using plugin storage '{Name}' (priority: {Priority}) for {Url}", plugin.PluginName, plugin.Priority, request.Url);
                        await pluginStorage.SaveAsync(result);
                        storageSuccess = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(ex, "Plugin storage '{Name}' failed for {Url}", plugin.PluginName, request.Url);

                        // 继续尝试下一个插件
                        continue;
                    }
                }

                // 如果所有插件都失败，使用默认存储提供器
                if (!storageSuccess)
                {
                    this.logger.LogInformation("All plugin storages failed, using default storage for {Url}", request.Url);
                    await this.storage.SaveAsync(result);
                }
            }
            else
            {
                // 否则使用默认存储提供器
                await this.storage.SaveAsync(result);
            }

            // 记录存储持续时间
            stopwatch.Stop();
            if (this.metrics != null)
            {
                try
                {
                    string? domain = null;
                    try
                    {
                        domain = new Uri(request.Url).Host;
                    }
                    catch (UriFormatException)
                    {
                        domain = "invalid_url";
                    }

                    this.metrics.RecordStorageDuration(domain, stopwatch.Elapsed.TotalMilliseconds, "database");
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failed to record storage metrics for {Url}", request.Url);
                }
            }
        }
        catch (Exception ex)
        {
            // 记录存储失败指标
            stopwatch.Stop();
            this.logger.LogError(ex, "Storage error for {Url}", request.Url);
            try
            {
                string? domain = null;
                try
                {
                    domain = new Uri(request.Url).Host;
                }
                catch (UriFormatException)
                {
                    domain = "invalid_url";
                }

                this.metrics?.RecordUrlFailed(domain, "storage_exception");
                this.metrics?.RecordError(domain, ex.GetType().Name);
                this.metrics?.RecordStorageDuration(domain, stopwatch.Elapsed.TotalMilliseconds, "error");
            }
            catch (Exception metricsEx)
            {
                this.logger.LogError(metricsEx, "Failed to record storage error metrics for {Url}", request.Url);
            }

            throw; // 存储错误应该被上层捕获并处理
        }
    }

    /// <summary>
    /// 监控并调整线程池大小.
    /// </summary>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>任务完成时的任务.</returns>
    private async Task MonitorAndAdjustThreadPoolAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && this.isRunning)
            {
                await Task.Delay(this.threadAdjustIntervalMs, cancellationToken);

                // 获取当前队列长度和工作线程数
                int queueLength = this.scheduler.QueuedCount;

                // 用存活线程数而不是任务列表长度：已退出的任务仍留在列表里，会把并发数算高
                int currentWorkerCount = Volatile.Read(ref this.liveWorkerCount);

                // 保存当前队列长度到历史记录
                this.queueLengthHistory.Add(queueLength);
                if (this.queueLengthHistory.Count > MaxHistoryPoints)
                {
                    this.queueLengthHistory.TryTake(out _);
                }

                // 调用自适应阈值管理器，根据历史数据动态调整队列阈值
                this.AdaptiveThresholdManager();

                // 在途请求数要提前读：缩容判据和自动停止都要用同一个值，
                // 两处各读一次可能出现"缩容时还有 1 个在途、自动停止时已经是 0"的错位
                int inFlight = Volatile.Read(ref this.inFlightRequests);

                // 伸缩判据本身是纯函数（<see cref="WorkerPoolTuner.Decide"/>），这里只负责执行：
                // 扩容看"每线程积压"而不是队列绝对长度，缩容要求"在途清零"——
                // 两条都是实测撞出来的边界，注释见 WorkerPoolTuner。
                var decision = WorkerPoolTuner.Decide(
                    queueLength,
                    currentWorkerCount,
                    this.minWorkerCount,
                    this.maxWorkerCount,
                    this.queueThresholdHigh,
                    this.queueThresholdLow,
                    inFlight,
                    this.lowQueueStreak);

                this.lowQueueStreak = decision.NextLowQueueStreak;

                if (decision.GrowBy > 0)
                {
                    this.AddWorkerThreads(decision.GrowBy);
                    this.logger.LogInformation(
                        "Increased worker count to {NewCount} due to backlog ({QueueLength} queued, {InFlight} in flight): {Reason}",
                        currentWorkerCount + decision.GrowBy,
                        queueLength,
                        inFlight,
                        decision.Reason);
                }
                else if (decision.ShrinkBy > 0)
                {
                    this.RemoveWorkerThreads(decision.ShrinkBy);
                    this.logger.LogInformation(
                        "Decreased worker count to {NewCount} due to low queue length ({QueueLength} queued, {InFlight} in flight): {Reason}",
                        currentWorkerCount - decision.ShrinkBy,
                        queueLength,
                        inFlight,
                        decision.Reason);
                }

                // 自动停止逻辑
                if (this.enableAutoStop)
                {
                    // "队列空"要连同"在途页面"一起看：最后一个页面往往已经在下载/渲染，
                    // 队列这时必然为空，单看队列会把 autoStopTimeout 一到就停机、
                    // 把还在渲染的整页连同 headless 兜底一起取消（实测 example.com 就这样被截成壳页）。
                    if (queueLength == 0 && inFlight == 0)
                    {
                        // 任务队列为空，记录起始时间
                        if (this.queueEmptyStartTime == null)
                        {
                            this.queueEmptyStartTime = DateTime.UtcNow;
                            this.logger.LogInformation("Task queue became empty. Auto-stop timer started.");
                        }
                        else
                        {
                            // 检查是否超过超时时间
                            if (DateTime.UtcNow - this.queueEmptyStartTime >= this.autoStopTimeout)
                            {
                                this.logger.LogInformation(
                                    "Auto-stop timeout reached. Queue has been empty for {Duration}. Stopping crawler.",
                                    DateTime.UtcNow - this.queueEmptyStartTime);
                                await this.StopAsync();
                                break;
                            }
                            else
                            {
                                this.logger.LogDebug(
                                    "Queue remains empty. Auto-stop timer: {Elapsed} / {Timeout}",
                                    DateTime.UtcNow - this.queueEmptyStartTime,
                                    this.autoStopTimeout);
                            }
                        }
                    }
                    else
                    {
                        // 队列不为空，或有页面还在处理：自动停止计时器归零
                        if (this.queueEmptyStartTime != null)
                        {
                            this.queueEmptyStartTime = null;
                            if (inFlight > 0)
                            {
                                this.logger.LogInformation(
                                    "Task queue is empty but {InFlight} request(s) still in flight. Auto-stop timer reset.",
                                    inFlight);
                            }
                            else
                            {
                                this.logger.LogInformation("Task queue is no longer empty. Auto-stop timer reset.");
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            this.logger.LogInformation("Thread pool monitoring task was canceled");
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Error in thread pool monitoring task");
        }
    }

    /// <summary>
    /// 添加工作线程.
    /// </summary>
    /// <param name="count">要添加的线程数.</param>
    private void AddWorkerThreads(int count)
    {
        if (this.cancellationTokenSource?.IsCancellationRequested == true || count <= 0)
        {
            return;
        }

        lock (this.workerTasksLock)
        {
            // 清掉已结束的任务，避免列表只增不减
            this.workerTasks.RemoveAll(task => task.IsCompleted);

            // 抬高目标数，否则新线程进队列后会被空闲判定立刻劝退
            int newTarget = Math.Min(this.maxWorkerCount, Volatile.Read(ref this.liveWorkerCount) + count);
            Volatile.Write(ref this.targetWorkerCount, newTarget);

            for (int i = 0; i < count; i++)
            {
                int workerId = Interlocked.Increment(ref this.nextWorkerId);
                this.workerTasks.Add(this.WorkerLoopAsync(workerId, this.cancellationTokenSource!.Token));
            }
        }
    }

    /// <summary>
    /// 移除工作线程.
    /// </summary>
    /// <param name="count">要移除的线程数.</param>
    private void RemoveWorkerThreads(int count)
    {
        if (count <= 0)
        {
            return;
        }

        // 只下调目标数：空闲线程在下一轮取不到任务时自行退出，避免直接从外部中断线程
        int live = Volatile.Read(ref this.liveWorkerCount);
        int newTarget = Math.Max(this.minWorkerCount, live - count);
        Volatile.Write(ref this.targetWorkerCount, newTarget);

        this.logger.LogInformation(
            "Lowered target worker count to {Target} (live: {Live})",
            newTarget,
            live);
    }

}
