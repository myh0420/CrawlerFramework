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
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal class Program
{
    /// <summary>
    /// 决定数据保护密钥落在哪：优先程序目录下的 keys（不碰系统盘）；
    /// 程序目录不可写时回退到用户目录，并把回退原因带回去，由启动日志讲清楚，不静默。
    /// </summary>
    /// <returns>密钥目录，以及回退原因（没回退则为 null）。</returns>
    private static (string Directory, string? FallbackReason) ResolveDataProtectionDirectory()
    {
        var preferred = Path.Combine(AppContext.BaseDirectory, "keys");
        try
        {
            Directory.CreateDirectory(preferred);
            return (preferred, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CrawlerFramework",
                "keys");
            Directory.CreateDirectory(fallback);
            return (fallback, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static async Task Main(string[] args)
    {
        // Windows 控制台默认走本地代码页（GBK），中文日志重定向到文件后全是乱码，
        // 启动体检这类关键提示就白打了，这里统一成 UTF-8。
        if (OperatingSystem.IsWindows())
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }

        var builder = WebApplication.CreateBuilder(args);

        // Antiforgery（表单令牌）会拉起 DataProtection，而它默认把密钥写到
        // %LOCALAPPDATA%\ASP.NET\DataProtection-Keys，也就是系统盘——框架隐式创建，日志里只有一行
        // "Using '...' as key repository"，用户的"程序产物一律不放 C 盘"约定就这么被悄悄破了。
        // 显式指到程序目录下的 keys：随程序目录一起备份/迁移，删程序目录即清干净。
        var dataProtectionKeys = ResolveDataProtectionDirectory();
        var dataProtection = builder.Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys.Directory))
            .SetApplicationName("CrawlerFramework");

        // 密钥默认是明文 XML（框架会警告 "No XML encryptor configured"）：能读这个目录的进程
        // 就能解开表单令牌。Windows 上挂 DPAPI —— 同机器同用户才解得开，正是这套程序的用法。
        if (OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }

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

        // 活动环形缓冲：Broadcaster 写、/api/Monitor/activity/recent 读。
        // 页面后开时「最近活动」靠它补齐——那些行原本只由 SignalR 实时推来，没有回溯来源。
        builder.Services.AddSingleton<CrawlerFramework.CrawlerCore.Monitoring.ActivityJournal>();
        builder.Services.AddSingleton<CapabilityProbe>();

        // 维护任务（RawData 清理 / blob 回收 / 索引裁剪）的运行状态：
        // 后台服务写、/status 读，放在单例里而不是让它们各写各的静态字段
        builder.Services.AddSingleton<CrawlerFramework.CrawlerCore.Maintenance.MaintenanceStatusRegistry>();

        // 存储初始化挪到后台：MySQL 冷启动建表实测 1~2 分钟，修前是在 app.RunAsync() 之前 await 的，
        // 那段时间端口根本没监听，探活只能拿到"连接被拒"，编排层据此重启一个其实正常的进程。
        builder.Services.AddSingleton<StorageStartupState>();
        builder.Services.AddHostedService<StorageStartupBootstrap>();

        // 壳页按域名诊断：兜底下载器写、/api/Monitor/diagnostics/shell 读。
        // 进程内、不落盘——它服务的是"现在这个站该不该调 minVisibleTextLength"这种即时问题。
        builder.Services.AddSingleton<CrawlerFramework.CrawlerEntity.Diagnostics.ShellPageDiagnostics>();

        var app = builder.Build();

        // 启动体检：缺组件只报警不拦启动，但要把“装什么”说清楚，别让能力静默降级。
        // 这一轮探测挪到后台：它会写探针文件、扫 Playwright 浏览器目录，整轮算完要 0.5~1 秒，
        // 而它原本是挡在 app.RunAsync() 前面的——端口干等着不监听，桌面壳就白等这一段。
        // 探测期间 /health 给占位报告（CapabilityReport.Probing，status 仍是 healthy），
        // 算完后自动换成真实结果；算不完或抛异常也不会让探活卡住或永久占位。
        var capabilityProbe = app.Services.GetRequiredService<CapabilityProbe>();
        var capabilityLogger = app.Services.GetRequiredService<ILogger<Program>>();

        // 先立旗再放任务：否则探活可能抢在后台任务进锁之前，就地算一遍，白改
        capabilityProbe.BeginWarmUp();
        _ = Task.Run(() =>
        {
            try
            {
                var report = capabilityProbe.Probe(forceRefresh: true);
                foreach (var check in report.Checks)
                {
                    var level = check.Status == CapabilityStatus.Ok ? LogLevel.Information : LogLevel.Warning;
                    capabilityLogger.Log(
                        level,
                        "能力自检 - {Name}: {Status} | {Detail}",
                        check.Name,
                        check.Status,
                        check.Detail);
                }

                capabilityLogger.LogInformation("能力自检完成，整体状态: {Status}", report.Status);
            }
            catch (Exception ex)
            {
                // 体检自己是只读探测，失败不该把进程带走，但必须留下痕迹
                capabilityLogger.LogWarning(ex, "后台能力自检失败（不影响服务运行）");
            }
        });

        if (dataProtectionKeys.FallbackReason is null)
        {
            capabilityLogger.LogInformation(
                "数据保护密钥目录: {Path}（{Protection}）",
                dataProtectionKeys.Directory,
                OperatingSystem.IsWindows() ? "DPAPI 加密" : "明文存储，非 Windows 平台没有可用的加密器");
        }
        else
        {
            capabilityLogger.LogWarning(
                "程序目录不可写，数据保护密钥回退到 {Path}（{Reason}）；建议把程序放到可写目录，别占系统盘",
                dataProtectionKeys.Directory,
                dataProtectionKeys.FallbackReason);
        }

        // 反爬检测的开关有两条来路，历史上只有一条是活的：
        // appsettings 的 crawlerConfig:AntiBot:enableDetection 要经 AdvancedCrawlConfiguration 进下载器，
        // 但本宿主调的是 AddAdvancedCrawler()（不带 configure），容器里那份是出厂默认对象。
        // 现在两条启动入口（页面 SignalR 与 POST control/start）都先按 appsettings 重建运行配置再启动，
        // 所以这个配置项生效；容器里那份出厂默认只影响"直接拿容器对象启动"的代码路径。
        // 这里仍把两者的差异报出来，免得以后有人照着容器对象判断"配置没接上"。
        var antiBotConfigured = app.Configuration["crawlerConfig:AntiBot:enableDetection"];
        var antiBotInContainer = app.Services.GetRequiredService<CrawlerFramework.CrawlerEntity.Configuration.AdvancedCrawlConfiguration>()
            .EnableAntiBotDetection;
        if (bool.TryParse(antiBotConfigured, out var antiBotFromFile) && antiBotInContainer != antiBotFromFile)
        {
            capabilityLogger.LogInformation(
                "容器内的 AdvancedCrawlConfiguration.EnableAntiBotDetection 是出厂默认（{InContainer}），与配置文件的 {FromFile} 不同；"
                + "两条启动入口（页面/control/start）都按配置文件重建运行配置，因此以配置文件的值为准，此差异只影响直接使用容器对象的代码路径",
                antiBotInContainer ?? false,
                antiBotFromFile);
        }

        // 存储初始化原来在这里 await：SQLite/文件是毫秒级看不出问题，MySQL 冷启动要 1~2 分钟，
        // 期间端口不监听、探活一律连接被拒。现在交给 StorageStartupBootstrap 在后台跑
        // （见 builder.Services.AddHostedService<StorageStartupBootstrap>()），状态由 /health 与 /ready 读取。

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
        // 这里只读存储初始化状态，不查统计（COUNT 在大表上会把探活拖成秒级），也不再自己触发初始化——
        // 那会和后台初始化抢同一把锁，把探活拖成按超时失败。
        var startupUtc = DateTime.UtcNow;
        app.MapGet("/health", (IServiceProvider services) =>
        {
            var storage = services.GetRequiredService<IStorageProvider>();
            var startup = services.GetRequiredService<StorageStartupState>().Snapshot();
            var engine = services.GetService<CrawlerEngine>();
            var capabilities = services.GetRequiredService<CapabilityProbe>().Probe();

            var payload = new
            {
                // 初始化期间报 starting 而不是 unhealthy：进程能收请求，只是后端还没建完表
                status = startup.Starting ? "starting" : (startup.Ready ? capabilities.Status : "unhealthy"),
                storage = storage.GetType().Name,
                storageReady = startup.Ready,
                storageState = startup.Phase.ToString(),
                storageInitSeconds = startup.ElapsedSeconds,
                storageError = startup.Error,
                crawler = engine?.CurrentStatus.ToString() ?? "not-registered",
                uptimeSeconds = (long)(DateTime.UtcNow - startupUtc).TotalSeconds,
                capabilities = capabilities.Checks.Select(c => new
                {
                    name = c.Name,
                    status = c.Status.ToString(),
                    detail = c.Detail,
                }),
                timeUtc = DateTime.UtcNow,
            };

            // 只有初始化真失败才 503：那确实不能服务。starting/degraded 都 200，
            // 否则"建表要 90 秒"会被当成"进程挂了"，重启循环永远跑不完初始化
            return startup.Phase == StorageStartupPhase.Failed
                ? Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Json(payload);
        });

        // 就绪探针：与 /health 分开，才能既不被重启、又不被提前导流
        // 初始化中 / 失败一律 503（别送流量），成功 200；liveness 继续用 /health
        app.MapGet("/ready", (IServiceProvider services) =>
        {
            var startup = services.GetRequiredService<StorageStartupState>().Snapshot();
            var payload = new
            {
                ready = startup.Ready,
                storage = startup.StorageName,
                state = startup.Phase.ToString(),
                elapsedSeconds = startup.ElapsedSeconds,
                error = startup.Error,
            };

            return startup.Ready
                ? Results.Json(payload)
                : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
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

            // 内容块仓库：下载器落盘与定时回收必须用同一个目录，否则 GC 扫的是另一个空目录。
            // 目录本身由 BlobDirectoryResolver 决定：显式 blobDirectory 优先，其次跟随显式配置的
            // fileSystemPath（否则 content 在数据盘、blobs 在 %LOCALAPPDATA%，备份漏一整块），
            // 两者都没配才用默认根。
            var blobDirectory = BlobDirectoryResolver.Resolve(
                storage["blobDirectory"],
                fileSystemPath,
                storageType);
            services.AddSingleton(new ContentBlobStore(blobDirectory));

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

            // 代理健康巡检：把 crawlerConfig:Proxy:testIntervalMinutes 真的接上线。
            // 以前这个键只在配置页里存在——校验器认、能改、回 200，但没有任何定时探测，
            // 代理被自动禁用后只能重启或手工 POST /proxies/test 才能回来。
            // 巡检器同理：构造参数是非泛型 ILogger?，必须显式给 ILogger<ProxyHealthMonitor>，
            // 否则"为什么没巡检"那条 Debug 永远写不出来
            services.AddSingleton<CrawlerFramework.CrawlerDownloader.Services.ProxyHealthMonitor>(sp =>
                new CrawlerFramework.CrawlerDownloader.Services.ProxyHealthMonitor(
                    sp.GetRequiredService<CrawlerFramework.CrawlerDownloader.Services.ProxyManager>(),
                    sp.GetService<ILogger<CrawlerFramework.CrawlerDownloader.Services.ProxyHealthMonitor>>()));
            services.AddHostedService<ProxyHealthHostedService>();

            // 代理供应商续期：供应商列表有有效期，靠"定期重拉 + 与上一批做差集"续期。
            // 拉列表本身必须直连（池子全挂时要能拉），失败绝不清空现有池子。
            services.AddSingleton<CrawlerFramework.CrawlerDownloader.Services.ProxySupplierClient>(sp =>
                new CrawlerFramework.CrawlerDownloader.Services.ProxySupplierClient(
                    sp.GetService<ILogger<CrawlerFramework.CrawlerDownloader.Services.ProxySupplierClient>>()));
            services.AddSingleton<CrawlerFramework.CrawlerDownloader.Services.ProxyPoolRefresher>(sp =>
                new CrawlerFramework.CrawlerDownloader.Services.ProxyPoolRefresher(
                    sp.GetRequiredService<CrawlerFramework.CrawlerDownloader.Services.ProxyManager>(),
                    sp.GetRequiredService<CrawlerFramework.CrawlerDownloader.Services.ProxySupplierClient>(),
                    sp.GetService<ILogger<CrawlerFramework.CrawlerDownloader.Services.ProxyPoolRefresher>>()));
            services.AddHostedService<ProxySupplierHostedService>();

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

                    // 墙钟上限可调：浏览器卡死时靠它把控制权交回抓取线程，
                    // 别让一个 hung 的驱动把 worker 永久占住（页面既不入库也不记错）
                    options.FallbackTimeout = int.TryParse(headless["fallbackTimeoutSeconds"], out var fallbackTimeout) && fallbackTimeout > 0
                        ? TimeSpan.FromSeconds(fallbackTimeout)
                        : TimeSpan.FromSeconds(45);
                    options.FallbackQuarantineThreshold = int.TryParse(headless["fallbackQuarantineThreshold"], out var threshold) ? threshold : 2;
                    options.FallbackQuarantineDuration = int.TryParse(headless["fallbackQuarantineSeconds"], out var quarantineSeconds) && quarantineSeconds > 0
                        ? TimeSpan.FromSeconds(quarantineSeconds)
                        : TimeSpan.FromMinutes(5);

                    // 判"壳页"看可见文字而不是 HTML 长度：577 字节的完整静态页曾被判成壳页，
                    // 每抓一次白起一次浏览器（单页 20~27 秒）。这里可调，调大 = 更多页面走浏览器。
                    options.MinVisibleTextLength = int.TryParse(headless["minVisibleTextLength"], out var minText) && minText >= 0
                        ? minText
                        : HeadlessRenderPolicy.DefaultMinVisibleTextLength;

                    // 按站点覆盖阈值：键是主机名、值是阈值。某条写错（非整数/负数）就跳过那一条，
                    // 不能让一处笔误把整个覆盖表连带全局值一起废掉
                    foreach (var child in headless.GetSection("minVisibleTextLengthByDomain").GetChildren())
                    {
                        if (!string.IsNullOrWhiteSpace(child.Key)
                            && int.TryParse(child.Value, out var perDomain) && perDomain >= 0)
                        {
                            options.MinVisibleTextLengthByDomain[child.Key] = perDomain;
                        }
                    }
                });
            }

            // 添加解析器
            services.AddCrawlerParser();

            // 会话 Cookie：初始注入（手工贴登录态）+ 可选落盘（默认关闭——Cookie 往往就是凭据本身）。
            // 先注册配置对象，AntiBotEvasionService 构造时按可选参数取。
            var sessionSection = configuration.GetSection("crawlerConfig:Session");
            var sessionConfig = new CrawlerFramework.CrawlerEntity.Configuration.SessionConfig
            {
                PersistCookies = bool.TryParse(sessionSection["persistCookies"], out var persistCookies) && persistCookies,
                CookieFile = sessionSection["cookieFile"],
            };
            foreach (var child in sessionSection.GetSection("seedCookies").GetChildren())
            {
                if (!string.IsNullOrWhiteSpace(child.Key) && !string.IsNullOrWhiteSpace(child.Value))
                {
                    sessionConfig.SeedCookies[child.Key] = child.Value!;
                }
            }

            services.AddSingleton(sessionConfig);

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