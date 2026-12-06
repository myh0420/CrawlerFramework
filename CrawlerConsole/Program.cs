// <copyright file="Program.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerConsole
{
    using CrawlerFramework.CrawlerCore;
    using CrawlerFramework.CrawlerCore.Logging;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerEntity.Models;
    using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 程序入口类.
    /// </summary>
    internal class Program
    {
        /// <summary>
        /// 程序入口点.
        /// </summary>
        private static async Task<int> Main(string[] args)
        {
            // blob-gc 需要直接跑到“存储 + blobs 目录”这一层，不经过宿主编排，也不启动爬虫
            if (args.Length > 0 && string.Equals(args[0], "blob-gc", StringComparison.OrdinalIgnoreCase))
            {
                return await BlobGcCommand.RunAsync(args).ConfigureAwait(false);
            }

            // 创建服务集合
            var services = new ServiceCollection();
            ConfigureServices(services);

            // 构建服务提供者
            var serviceProvider = services.BuildServiceProvider();
            var crawler = serviceProvider.GetRequiredService<CrawlerEngine>();

            // 配置爬虫
            var config = new AdvancedCrawlConfiguration
            {
                MaxConcurrentTasks = 5,
                MaxDepth = 2,
                MaxPages = 100,
                RequestDelay = TimeSpan.FromMilliseconds(1000),
                AllowedDomains = ["example.com"],

                // 新增配置
                EnableAntiBotDetection = true,
                RespectRobotsTxt = true,
                MemoryLimitMB = 500,
                RetryPolicy = new RetryPolicy
                {
                    MaxRetries = 3,
                    InitialDelay = TimeSpan.FromSeconds(1),
                    BackoffMultiplier = 2.0,
                },
                ProxySettings = new ProxySettings
                {
                    Enabled = false,
                },
                MonitoringSettings = new MonitoringSettings
                {
                    EnableMetrics = true,
                    MetricsIntervalSeconds = 30,
                },
            };

            // 注册事件
            // crawler.OnCrawlCompleted += (s, e) =>
            // {
            //    Console.WriteLine($"Completed: {e.Result.Request.Url}");
            // };

            // crawler.OnCrawlError += (s, e) =>
            // {
            //    Console.WriteLine($"Error: {e.Request.Url} - {e.Exception.Message}");
            // };
            // var crawler = serviceProvider.GetRequiredService<CrawlerEngine>();

            // 注册所有事件
            crawler.OnCrawlCompleted += (s, e) =>
            {
                Console.WriteLine($"[COMPLETED] {e.Url} (Depth: {e.Depth}, Content-Type: {e.ContentType})");
            };

            crawler.OnCrawlError += (s, e) =>
            {
                Console.WriteLine($"[ERROR] {e.Url} (Depth: {e.Depth}): {e.ErrorMessage} - {e.Exception.Message}");
            };

            crawler.OnUrlDiscovered += (s, e) =>
            {
                Console.WriteLine($"[DISCOVERED] Found {e.AddedUrls} new URLs from {e.SourceUrl}, Total discovered: {e.DiscoveredUrls.Count}");
            };

            crawler.OnStatusChanged += (s, e) =>
            {
                Console.WriteLine($"[STATUS] {e.PreviousStatus} → {e.CurrentStatus}: {e.Message}");
            };

            // 启动爬虫
            await crawler.StartAsync(config);

            // 添加种子URL
            await crawler.AddSeedUrlsAsync([
                "https://yy.suyang123.com/words/everyone.html",
                "https://yy.suyang123.com/chuzhong/qinianji/wyb_2024shangce_words2.html"
            ]);

            Console.WriteLine("Crawler started. Will automatically stop when queue is empty for 30 seconds...");

            // 等待爬虫自动停止（通过监控IsRunning属性）
            while (crawler.IsRunning)
            {
                await Task.Delay(1000);
            }

            Console.WriteLine("Crawler has stopped automatically.");
            await crawler.StopAsync();
            return 0;
        }

        // 高级配置示例 - 在 CrawlerConsole/Program.cs 中

        /// <summary>
        /// 配置服务依赖注入.
        /// </summary>
        /// <param name="services">服务集合.</param>
        private static void ConfigureServices(IServiceCollection services)
        {
            // 添加日志
            services.AddLogging(builder =>
            {
                builder.AddConsole();
                builder.AddDebug();
                builder.SetMinimumLevel(LogLevel.Debug);
                builder.AddFilter("Microsoft", LogLevel.Warning);
                builder.AddFilter("System", LogLevel.Warning);

                // 需要留档时设置 CRAWLER_LOG_DIR，日志按大小滚动，默认不落盘
                var logDirectory = Environment.GetEnvironmentVariable("CRAWLER_LOG_DIR");
                if (!string.IsNullOrWhiteSpace(logDirectory))
                {
                    builder.AddProvider(new RollingFileLoggerProvider(new RollingFileLoggerOptions
                    {
                        Directory = logDirectory,
                        FileNamePrefix = "crawler-console",
                    }));
                }
            });

            // 添加配置服务
            services.AddCrawlerConfiguration();

            // 添加高级爬虫服务
            services.AddAdvancedCrawler(config =>
            {
                // 可以在这里配置默认值
                config.EnableAntiBotDetection = true;
                config.RespectRobotsTxt = true;
            });

            // 大模型抽取：无 appsettings 时读 CRAWLER_AI_* 环境变量，未启用则不替换本地规则
            services.AddLlmAIHelper();

            // 添加HttpClient并配置
            services.AddHttpClient("CrawlerClient", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Add(
                    "User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            });

            // 添加爬虫核心服务
            services.AddCrawlerCore();

            // 配置存储：后端由环境变量 CRAWLER_STORAGE 决定（FileSystem / SQLite / MySQL / MongoDB），
            // MySQL 连接串从 CRAWLER_MYSQL_CONN 读取，不要把明文密码写进代码。
            var storageType = Environment.GetEnvironmentVariable("CRAWLER_STORAGE") ?? "FileSystem";
            var mysqlConnectionString = Environment.GetEnvironmentVariable("CRAWLER_MYSQL_CONN");

            if (string.Equals(storageType, "MySQL", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(mysqlConnectionString))
            {
                Console.WriteLine("[警告] CRAWLER_STORAGE=MySQL 但未设置 CRAWLER_MYSQL_CONN，回退到 FileSystem 存储。");
                storageType = "FileSystem";
            }

            if (string.Equals(storageType, "SQLite", StringComparison.OrdinalIgnoreCase))
            {
                services.AddSQLiteStorage(Environment.GetEnvironmentVariable("CRAWLER_SQLITE_PATH") ?? CrawlerDefaults.SqliteDatabasePath);
            }
            else if (string.Equals(storageType, "MySQL", StringComparison.OrdinalIgnoreCase))
            {
                services.AddMySQLStorage(mysqlConnectionString!);
            }
            else if (string.Equals(storageType, "MongoDB", StringComparison.OrdinalIgnoreCase))
            {
                services.AddMongoDBStorage(Environment.GetEnvironmentVariable("CRAWLER_MONGO_URL") ?? "mongodb://localhost:27017");
            }
            else
            {
                services.AddFileSystemStorage(Environment.GetEnvironmentVariable("CRAWLER_FS_PATH") ?? CrawlerDefaults.FileSystemDirectory);
            }

            // 配置下载器
            services.AddCrawlerDownloader(useProxies: false);

            // 配置解析器
            services.AddCrawlerParser();

            // 配置调度器
            services.AddCrawlerScheduler();

            // 注册配置
            services.Configure<CrawlConfiguration>(config =>
            {
                config.MaxConcurrentTasks = 5;
                config.MaxDepth = 3;
                config.MaxPages = 1000;
                config.RequestDelay = TimeSpan.FromMilliseconds(500);
                config.TimeoutSeconds = 30;
            });
        }
    }
}