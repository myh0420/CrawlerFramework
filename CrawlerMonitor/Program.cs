// <copyright file="Program.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using System;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerCore.Logging;
using CrawlerFramework.CrawlerCore.Services;
using CrawlerFramework.CrawlerDownloader.Headless;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerMonitor.Hubs;
using CrawlerFramework.CrawlerMonitor.Services;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal class Program
{
    private static async Task Main(string[] args)
    {
        // Windows 控制台默认走本地代码页（GBK），中文日志重定向到文件后全是乱码，
        // 启动体检这类关键提示就白打了，这里统一成 UTF-8。
        if (OperatingSystem.IsWindows())
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }

        var builder = WebApplication.CreateBuilder(args);

        // Add services to the container.
        builder.Services.AddControllersWithViews();
        builder.Services.AddSignalR();

        // 配置日志
        builder.Services.AddLogging(logging =>
        {
            logging.AddConsole();
            logging.AddDebug();
            logging.SetMinimumLevel(LogLevel.Information);

            // 滚动文件日志：console 重定向在容器/服务里重启就丢，排障需要能翻历史
            var fileSection = builder.Configuration.GetSection("Logging:File");
            if (fileSection.GetValue("Enabled", false))
            {
                var minimumLevel = Enum.TryParse<LogLevel>(fileSection["MinimumLevel"], ignoreCase: true, out var parsed)
                    ? parsed
                    : LogLevel.Information;

                logging.AddProvider(new RollingFileLoggerProvider(new RollingFileLoggerOptions
                {
                    Directory = string.IsNullOrWhiteSpace(fileSection["Directory"])
                        ? Path.Combine(AppContext.BaseDirectory, "logs")
                        : fileSection["Directory"]!,
                    FileNamePrefix = string.IsNullOrWhiteSpace(fileSection["FileNamePrefix"])
                        ? "crawler-monitor"
                        : fileSection["FileNamePrefix"]!,
                    MaxFileBytes = fileSection.GetValue("MaxFileBytes", 10 * 1024 * 1024),
                    RetentionFiles = fileSection.GetValue("RetentionFiles", 5),
                    MinimumLevel = minimumLevel,
                }));
            }
        });

        // 配置爬虫服务
        ConfigureCrawlerServices(builder.Services, builder.Configuration);

        // 添加Razor页面服务（如果需要使用Razor页面）
        builder.Services.AddRazorPages();

        // 引擎事件 → SignalR 的唯一订阅点（单例 + 后台服务）
        builder.Services.AddSingleton<CrawlerEventBroadcaster>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CrawlerEventBroadcaster>());
        builder.Services.AddSingleton<CapabilityProbe>();

        // 维护任务（RawData 清理 / blob 回收 / 索引裁剪）的运行状态：
        // 后台服务写、/status 读，放在单例里而不是让它们各写各的静态字段
        builder.Services.AddSingleton<CrawlerFramework.CrawlerCore.Maintenance.MaintenanceStatusRegistry>();

        var app = builder.Build();

        // 启动体检：缺组件只报警不拦启动，但要把“装什么”说清楚，别让能力静默降级。
        var capabilityReport = app.Services.GetRequiredService<CapabilityProbe>().Probe(forceRefresh: true);
        var capabilityLogger = app.Services.GetRequiredService<ILogger<Program>>();
        foreach (var check in capabilityReport.Checks)
        {
            var level = check.Status == CapabilityStatus.Ok ? LogLevel.Information : LogLevel.Warning;
            capabilityLogger.Log(
                level,
                "能力自检 - {Name}: {Status} | {Detail}",
                check.Name,
                check.Status,
                check.Detail);
        }

        capabilityLogger.LogInformation("能力自检完成，整体状态: {Status}", capabilityReport.Status);

        // 存储初始化不能只挂在 /health 上：SQLite 的连接是懒打开的（要 InitializeAsync 才 OpenAsync），
        // 第一个打到 /statistics、/api-responses 这类端点的请求会拿到 "The connection is not open"。
        // 这里启动时先初始化一次；失败不拦启动（/health 会继续报不健康），但必须把原因写进日志。
        try
        {
            await app.Services.GetRequiredService<IStorageProvider>().InitializeAsync();
            capabilityLogger.LogInformation(
                "存储已初始化：{Storage}",
                app.Services.GetRequiredService<IStorageProvider>().GetType().Name);
        }
        catch (Exception ex)
        {
            capabilityLogger.LogError(ex, "存储初始化失败，统计与索引端点会不可用；/health 会继续暴露该状态");
        }

        // Configure the HTTP request pipeline.
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Home/Error");
            app.UseHsts();
        }

        app.UseHttpsRedirection();

        // 只暴露 wwwroot。之前把 Views 目录也挂成 /Views 并把 .cshtml/.cs 映射为 text/plain，
        // 等于把服务端源码开放下载；而且发布目录里没有 Views 时 PhysicalFileProvider 会直接抛异常。
        app.UseStaticFiles();
        app.UseRouting();
        app.UseAuthorization();

        // 可选：为特定控制器添加自定义路由
        app.MapControllerRoute(
            name: "default",
            pattern: "{controller=Home}/{action=Index}/{id?}");

        app.MapControllerRoute(
            name: "config",
            pattern: "{controller=Config}/{action=Index}");

        // app.MapControllerRoute(
        //    name: "testconfig",
        //    pattern: "{controller=TestConfig}/{action=Index}");

        // 调试：列出所有路由（仅在 Configuration["CRAWLER_DEBUG_ROUTES"]=="1" 时开启）
        if (string.Equals(builder.Configuration["CRAWLER_DEBUG_ROUTES"], "1", StringComparison.Ordinal))
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/debug-routes")
                {
                    var endpoints = app.Services.GetService<IEnumerable<EndpointDataSource>>();
                    foreach (var endpoint in endpoints?.SelectMany(e => e.Endpoints) ?? [])
                    {
                        if (endpoint is RouteEndpoint routeEndpoint)
                        {
                            await context.Response.WriteAsync(
                                $"{routeEndpoint.DisplayName} : {string.Join(", ", routeEndpoint.RoutePattern.Parameters)}\n");
                        }
                    }

                    return;
                }

                await next();
            });
        }

        // API routes
        // 健康检查：容器编排与负载均衡靠它判断实例是否可用。
        // 这里只探“存储能不能初始化”，不查统计（COUNT 在大表上会把探活拖成秒级）。
        var startupUtc = DateTime.UtcNow;
        app.MapGet("/health", async (IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var storage = services.GetRequiredService<IStorageProvider>();
            var engine = services.GetService<CrawlerEngine>();
            var capabilities = services.GetRequiredService<CapabilityProbe>().Probe();

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await storage.InitializeAsync().WaitAsync(timeout.Token);

                // degraded 仍返回 200：容器探活只看“能不能服务”，能力缺失不该触发重启循环
                return Results.Json(new
                {
                    status = capabilities.Status,
                    storage = storage.GetType().Name,
                    crawler = engine?.CurrentStatus.ToString() ?? "not-registered",
                    uptimeSeconds = (long)(DateTime.UtcNow - startupUtc).TotalSeconds,
                    capabilities = capabilities.Checks.Select(c => new
                    {
                        name = c.Name,
                        status = c.Status.ToString(),
                        detail = c.Detail,
                    }),
                    timeUtc = DateTime.UtcNow,
                });
            }
            catch (Exception ex)
            {
                return Results.Json(
                    new
                    {
                        status = "unhealthy",
                        storage = storage.GetType().Name,
                        error = ex.Message,
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapHub<CrawlerHub>("/crawlerHub");
        app.MapControllers();

        await app.RunAsync();

        static void ConfigureCrawlerServices(IServiceCollection services, IConfiguration configuration)
        {
            // 添加配置服务
            services.AddCrawlerConfiguration();

            // 以前这里无条件 AddStorageProvider()，直接用 CrawlerDefaults 的默认目录，
            // 导致 appsettings 里写的 Storage.type / fileSystemPath 完全不生效（页面永远读到 0 条）。
            var storage = configuration.GetSection("crawlerConfig:Storage");
            var storageType = (storage["type"] ?? "FileSystem").Trim();
            var fileSystemPath = storage["fileSystemPath"];
            var connection = storage["databaseConnection"];

            switch (storageType.ToLowerInvariant())
            {
                case "sqlite":
                    services.AddSQLiteStorage(ExtractSqlitePath(connection));
                    break;
                case "mysql":
                    services.AddMySQLStorage(connection);
                    break;
                case "mongodb":
                case "mongo":
                    services.AddMongoDBStorage(connection);
                    break;
                default:
                    services.AddFileSystemStorage(string.IsNullOrWhiteSpace(fileSystemPath) ? null : fileSystemPath);
                    break;
            }

            // 添加爬虫核心服务
            services.AddAdvancedCrawler();

            // 大模型抽取：crawlerConfig:AI 里 enabled=true 时才接管 IAIHelper，否则仍是本地规则
            services.AddLlmAIHelper(configuration);

            // 内容块仓库：下载器落盘与定时回收必须用同一个目录，否则 GC 扫的是另一个空目录
            var blobDirectory = storage["blobDirectory"];
            services.AddSingleton(new ContentBlobStore(string.IsNullOrWhiteSpace(blobDirectory) ? null : blobDirectory));

            // 定时回收（默认关闭，见 crawlerConfig:Storage:BlobGc）
            services.AddSingleton(sp => new BlobGarbageCollector(
                sp.GetRequiredService<IStorageProvider>(),
                sp.GetRequiredService<ContentBlobStore>(),
                sp.GetRequiredService<ILogger<BlobGarbageCollector>>()));
            services.AddHostedService<BlobGcHostedService>();

            // 破坏性清理的二次确认令牌（进程内、5 分钟、一次性）
            services.AddSingleton(new MaintenanceConfirmationStore());

            // 接口索引保留策略（默认关闭，见 crawlerConfig:Storage:ApiIndexRetention）
            services.AddHostedService<ApiIndexRetentionHostedService>();

            // 历史原始字节清理（默认关闭 + dryRun，见 crawlerConfig:Storage:RawDataCleanup）
            services.AddHostedService<RawDataCleanupHostedService>();

            services.AddCrawlerCore();

            // 或者使用SQLite: services.AddSQLiteStorage("crawler.db");

            // 添加下载器
            services.AddCrawlerDownloader(useProxies: false);

            // 动态渲染兜底：默认开启，配 enabled=false 才关；浏览器起不来只在日志里报警，不影响直连抓取。
            // 打开后仅在直连结果是 JS 壳页时才启动浏览器，同时捕获 XHR/fetch 的 JSON 响应。
            var headless = configuration.GetSection("crawlerConfig:Headless");
            // RawData 策略只有 Downloads 一个入口，无头兜底跟着它走，否则关了也等于没关。
            // 缺省不保留：没写这一项时两边都取 false，不能靠"解析失败即 true"兜底。
            var includeRawData = bool.TryParse(
                configuration.GetSection("crawlerConfig:Downloads")["includeRawData"],
                out var rawDataFlag) && rawDataFlag;

            if (!bool.TryParse(headless["enabled"], out var headlessEnabled) || headlessEnabled)
            {
                services.AddHeadlessFallback(options =>
                {
                    options.Headless = !bool.TryParse(headless["headless"], out var headful) || headful;
                    options.IncludeRawData = includeRawData;
                    options.MaxConcurrentPages = int.TryParse(headless["maxConcurrentPages"], out var pages) ? pages : 2;
                    options.CaptureApiResponses = !bool.TryParse(headless["captureApiResponses"], out var capture) || capture;
                    options.MaxCapturedResponses = int.TryParse(headless["maxCapturedResponses"], out var maxResponses) ? maxResponses : 20;
                    options.MaxCapturedResponseChars = int.TryParse(headless["maxCapturedResponseChars"], out var maxChars) ? maxChars : 32768;
                });
            }

            // 添加解析器
            services.AddCrawlerParser();

            // 添加调度器
            services.AddCrawlerScheduler();

            // 添加HttpClient
            services.AddHttpClient();
        }

        // SQLiteStorage 要的是文件路径，配置里却常写成连接串
        static string? ExtractSqlitePath(string? connection)
        {
            if (string.IsNullOrWhiteSpace(connection))
            {
                return null;
            }

            const string prefix = "Data Source=";
            return connection.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? connection[prefix.Length..].Trim()
                : connection.Trim();
        }
    }
}