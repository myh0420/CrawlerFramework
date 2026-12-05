// <copyright file="Program.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using System;
using CrawlerFramework.CrawlerCore;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerMonitor.Hubs;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal class Program
{
    private static void Main(string[] args)
    {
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
        });

        // 配置爬虫服务
        ConfigureCrawlerServices(builder.Services, builder.Configuration);

        // 添加Razor页面服务（如果需要使用Razor页面）
        builder.Services.AddRazorPages();

        // 引擎事件 → SignalR 的唯一订阅点（单例 + 后台服务）
        builder.Services.AddSingleton<CrawlerEventBroadcaster>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CrawlerEventBroadcaster>());

        var app = builder.Build();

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
        app.MapHub<CrawlerHub>("/crawlerHub");
        app.MapControllers();

        app.Run();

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

            services.AddCrawlerCore();

            // 或者使用SQLite: services.AddSQLiteStorage("crawler.db");

            // 添加下载器
            services.AddCrawlerDownloader(useProxies: false);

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