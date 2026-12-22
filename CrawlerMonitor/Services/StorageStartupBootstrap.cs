// <copyright file="StorageStartupBootstrap.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 把存储初始化挪到后台，让 HTTP 监听不必等它.
/// </summary>
/// <remarks>
/// <para>
/// 修前 <c>Program.cs</c> 在 <c>app.RunAsync()</c> 之前 <c>await InitializeAsync()</c>。
/// SQLite/文件后端是毫秒级，看不出问题；MySQL 冷启动要逐条 <c>CREATE TABLE</c> + 补列，
/// 实测 1~2 分钟，这段时间 Kestrel 还没开始监听，探活只能得到连接被拒。
/// </para>
/// <para>
/// 现在由这个后台服务在宿主启动时触发初始化，<c>StartAsync</c> 立即返回、Kestrel 照常绑定；
/// 进度写进 <see cref="StorageStartupState"/>，由 <c>/health</c>（存活）与 <c>/ready</c>（就绪）分别呈现。
/// </para>
/// <para>
/// 失败照旧只记日志、不拦启动：存储起不来时业务端点会各自报错，但进程不该因此退出——
/// 退出只会让编排层陷入"重启完成不了初始化"的循环。
/// </para>
/// </remarks>
public sealed class StorageStartupBootstrap : BackgroundService
{
    private readonly IStorageProvider storage;
    private readonly StorageStartupState state;
    private readonly ILogger<StorageStartupBootstrap> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StorageStartupBootstrap"/> class.
    /// </summary>
    /// <param name="storage">存储提供程序.</param>
    /// <param name="state">初始化状态.</param>
    /// <param name="logger">日志.</param>
    public StorageStartupBootstrap(
        IStorageProvider storage,
        StorageStartupState state,
        ILogger<StorageStartupBootstrap> logger)
    {
        this.storage = storage;
        this.state = state;
        this.logger = logger;
    }

    /// <summary>
    /// 后台执行初始化.
    /// </summary>
    /// <param name="stoppingToken">停止信号.</param>
    /// <returns>任务.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 必须让出：BackgroundService.StartAsync 会同步跑到第一个 await，
        // 这里若直接 await 连接打开，等于又把监听顶住（只是换了个地方）
        await Task.Yield();

        var name = this.storage.GetType().Name;
        this.state.MarkStarted(name);
        this.logger.LogInformation(
            "存储初始化开始：{Storage}。HTTP 已在监听，/health 报 starting、/ready 报 503，建表期间探活不会连接被拒。",
            name);

        var startedAt = DateTime.UtcNow;
        try
        {
            await this.storage.InitializeAsync().WaitAsync(stoppingToken);
            this.state.MarkReady();
            this.logger.LogInformation(
                "存储已初始化：{Storage}，耗时 {Elapsed:F1}s，/ready 转 200。",
                name,
                (DateTime.UtcNow - startedAt).TotalSeconds);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            this.logger.LogInformation("存储初始化在停止信号下中断：{Storage}", name);
        }
        catch (Exception ex)
        {
            this.state.MarkFailed(ex);
            this.logger.LogError(
                ex,
                "存储初始化失败，统计与索引端点会不可用；/health 报 unhealthy、/ready 持续 503，但进程不退出");
        }
    }
}
