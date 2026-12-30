// <copyright file="CrawlerServiceCollectionExtensions.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection
{
    using CrawlerFramework.CrawlerCore;
    using CrawlerFramework.CrawlerCore.Security;
    using CrawlerFramework.CrawlerCore.AI;
    using CrawlerFramework.CrawlerCore.AntiBot;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.AntiBot;
    using CrawlerFramework.CrawlerCore.Configuration;
    using CrawlerFramework.CrawlerCore.ErrorHandling;
    using CrawlerFramework.CrawlerCore.Export;
    using CrawlerFramework.CrawlerCore.Extractors;
    using CrawlerFramework.CrawlerCore.Health;
    using CrawlerFramework.CrawlerCore.Metrics;
    using CrawlerFramework.CrawlerCore.Plugins;
    using CrawlerFramework.CrawlerCore.Retry;
    using CrawlerFramework.CrawlerCore.Robots;
    using CrawlerFramework.CrawlerCore.Services;
    using CrawlerFramework.CrawlerCore.Utils;
    using CrawlerFramework.CrawlerDownloader;
    using CrawlerFramework.CrawlerDownloader.Services;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using CrawlerFramework.CrawlerParser;
    using CrawlerFramework.CrawlerScheduler;
    using CrawlerFramework.CrawlerStorage;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.DependencyInjection.Extensions;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Configuration;
    using System.Globalization;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;

    /// <summary>
    /// 爬虫服务集合扩展方法.
    /// </summary>
    public static class CrawlerServiceCollectionExtensions
    {
        // 添加配置服务

        /// <summary>
        /// 添加爬虫配置服务.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="configPath">配置文件路径.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        public static IServiceCollection AddCrawlerConfiguration(this IServiceCollection services, string configPath = "appsettings.json")
        {
            services.AddSingleton<IConfigValidator, ConfigValidator>();
            services.AddSingleton<ISecurityService, AesSecurityService>();

            // 先创建一个临时的JsonConfigService来加载初始配置
            services.AddSingleton(provider =>
            {
                var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
                var validator = provider.GetRequiredService<IConfigValidator>();
                var securityService = provider.GetRequiredService<ISecurityService>();

                // 创建临时JsonConfigService加载本地配置
                var tempConfigService = new JsonConfigService(
                    logger: loggerFactory.CreateLogger<JsonConfigService>(),
                    validator: validator,
                    securityService: securityService,
                    defaultConfigPath: configPath);

                // 同步加载配置（在DI容器构建期间）
                var localConfig = tempConfigService.LoadConfigAsync().GetAwaiter().GetResult();

                // 使用ConfigServiceFactory创建最终的配置服务
                // 必须把 configPath 一起传下去：JsonConfigService 分支以前用的是它自己的默认值
                // （相对当前目录的 "appsettings.json"），和这里实际读的路径可能不是一个文件
                var configService = ConfigServiceFactory.CreateConfigService(loggerFactory, validator, localConfig, configPath);

                // 如果是ConsulConfigService，启动监控
                if (configService is ConsulConfigService consulConfigService)
                {
                    consulConfigService.StartMonitoring();
                }
                else if (configService is JsonConfigService jsonConfigService)
                {
                    // 如果是JsonConfigService，启动文件监控
                    jsonConfigService.WatchConfigFile(configPath);
                }

                return configService;
            });

            return services;
        }

        /// <summary>
        /// 添加爬虫核心服务.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        public static IServiceCollection AddCrawlerCore(this IServiceCollection services)
        {
            // services.TryAddSingleton<IStorage, SimpleUrlFilter>();
            // 注册服务和组件
            services.TryAddSingleton<IUrlFilter, SimpleUrlFilter>();
            services.TryAddSingleton<IDomainDelayManager>(sp =>
            {
                var manager = new SimpleDomainDelayManager();

                // 默认 1 秒 / 5 并发是库层面的兜底值，实际以 crawlerConfig:Basic 为准：
                // requestDelay 决定每域名最小请求间隔，perDomainMaxConcurrency 决定同域并发上限。
                //
                // 这里必须先读 IConfiguration，不能再只依赖 IConfigService.GetCurrentConfig()：
                // 该单例工厂常早于配置服务初始化执行，拿到的只是 BasicConfig 的默认值
                // （500ms / 2），appsettings 里写的 requestDelay 会被静默忽略。
                var basicSection = sp.GetService<IConfiguration>()?.GetSection("crawlerConfig:Basic");
                var configuredDelay = ReadRequestDelay(basicSection);
                var configuredConcurrency = ReadPerDomainConcurrency(basicSection);

                // 封禁退避参数和限速参数同源：都从 crawlerConfig 读，缺省时用库内默认值
                manager.ConfigureBlockBackoff(
                    ReadBlockBackoff(sp.GetService<IConfiguration>()?.GetSection("crawlerConfig:AntiBot:BlockBackoff")));

                if (configuredDelay.HasValue || configuredConcurrency.HasValue)
                {
                    manager.Configure(
                        configuredDelay ?? TimeSpan.FromMilliseconds(500),
                        configuredConcurrency ?? 2);

                    // 配置值与实际生效值不一致时给一条告警，避免以为关掉了限速其实还在 1 秒/页
                    if (configuredDelay is { } delay)
                    {
                        var delayLogger = sp.GetService<ILoggerFactory>()
                            ?.CreateLogger("CrawlerFramework.CrawlerCore.Services.SimpleDomainDelayManager");

                        if (delay == TimeSpan.Zero)
                        {
                            delayLogger?.LogWarning(
                                "requestDelay=0，每域名限速已关闭（封禁退避和 perDomainMaxConcurrency 仍然生效）");
                        }
                        else if (delay < TimeSpan.Zero)
                        {
                            delayLogger?.LogWarning(
                                "requestDelay={Delay} 为负数，不是有效的限速值，已按安全默认 1 秒/域名处理；要关闭限速请配置 0",
                                delay);
                        }
                        else if (delay < TimeSpan.FromMilliseconds(100))
                        {
                            delayLogger?.LogWarning(
                                "requestDelay={Delay} 低于最小间隔，已按 100ms/域名生效",
                                delay);
                        }
                    }
                }

                var configService = sp.GetService<IConfigService>();
                if (configService == null)
                {
                    return manager;
                }

                static void Apply(SimpleDomainDelayManager target, AppCrawlerConfig config)
                {
                    var basic = config?.CrawlerConfig?.Basic;
                    if (basic != null)
                    {
                        target.Configure(basic.RequestDelay, basic.PerDomainMaxConcurrency);
                    }

                    // 退避参数也要跟着热更新走，否则改了配置得重启才生效
                    var backoff = config?.CrawlerConfig?.AntiBot?.BlockBackoff;
                    if (backoff != null)
                    {
                        target.ConfigureBlockBackoff(backoff);
                    }
                }

                try
                {
                    // IConfiguration 里没有 Basic 时（纯库调用场景）才回退到配置服务，
                    // 否则配置服务在此刻常常还没初始化，会拿默认值把上面读到的配置覆盖掉。
                    if (!configuredDelay.HasValue && !configuredConcurrency.HasValue)
                    {
                        var current = configService.GetCurrentConfig();
                        if (current?.CrawlerConfig?.Basic != null)
                        {
                            Apply(manager, current);
                        }
                    }

                    // 配置热更新后同步生效，不用重启进程
                    configService.ConfigChanged += (_, e) => Apply(manager, e.NewConfig);
                }
                catch (Exception)
                {
                    // 配置读不出来时保留已应用的配置，限速照旧生效，不因为配置问题让爬虫起不来
                }

                return manager;
            });

            // 注册内容提取器
            services.TryAddSingleton<IContentExtractor, LinkExtractor>();
            services.TryAddSingleton<IContentExtractor, MetadataExtractor>();
            services.TryAddSingleton<IContentExtractor, ContentExtractor>();

            // 注册错误处理服务
            services.TryAddSingleton<IErrorHandlingService, ErrorHandlingService>();

            // 注册插件加载器
            services.TryAddSingleton<IPluginLoader, PluginLoader>();

            // 注册核心服务，使用工厂方法注入高级服务（如果已注册）
            services.TryAddSingleton<CrawlerEngine>(sp =>
            {
                return new CrawlerEngine(
                    scheduler: sp.GetRequiredService<IScheduler>(),
                    downloader: sp.GetRequiredService<IDownloader>(),
                    parser: sp.GetRequiredService<IParser>(),
                    storage: sp.GetRequiredService<IStorageProvider>(),
                    logger: sp.GetRequiredService<ILogger<CrawlerEngine>>(),
                    metadataStore: sp.GetService<IMetadataStore>(),
                    antiBotService: sp.GetService<AntiBotDetectionService>(),
                    retryStrategy: sp.GetService<AdaptiveRetryStrategy>(),
                    robotsTxtParser: sp.GetService<RobotsTxtParser>(),
                    metrics: sp.GetService<ICrawlerMetrics>(),
                    pluginLoader: sp.GetService<IPluginLoader>(),
                    failureLedger: sp.GetService<CrawlerFramework.CrawlerCore.Metrics.RunFailureLedger>(),
                    rateLimitWaits: sp.GetService<CrawlerFramework.CrawlerCore.Metrics.RateLimitWaitRegistry>());
            });

            return services;
        }

        // 新增：添加高级爬虫服务

        /// <summary>
        /// 添加高级爬虫服务.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="configure">配置回调.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        public static IServiceCollection AddAdvancedCrawler(this IServiceCollection services, Action<AdvancedCrawlConfiguration>? configure = null)
        {
            // 创建默认配置
            var config = new AdvancedCrawlConfiguration();
            configure?.Invoke(config);

            services.AddSingleton(config);

            // 注册高级服务
            // 反爬检测器以接口注册，默认七件套由容器注入，便于替换与单元测试
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAntiBotDetector, CaptchaDetector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAntiBotDetector, RateLimitDetector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAntiBotDetector, IpBlockDetector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAntiBotDetector, JsChallengeDetector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAntiBotDetector, CookieTrackingDetector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAntiBotDetector, UserAgentDetector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAntiBotDetector, RequestDelayDetector>());

            services.TryAddSingleton<AntiBotDetectionService>();
            services.TryAddSingleton<IAntiBotEvasionService, AntiBotEvasionService>();
            services.TryAddSingleton<AdaptiveRetryStrategy>(sp =>
                new AdaptiveRetryStrategy(
                    sp.GetService<ILogger<AdaptiveRetryStrategy>>(),
                    config.RetryPolicy?.MaxRetries ?? 3));
            services.TryAddSingleton<DataExportService>();
            services.TryAddSingleton<ICrawlerMetrics, CrawlerMetrics>();

            // 运行期失败账本：终局失败（进死信）不落库，只能记在内存里，
            // /api/Monitor/errors/statistics 用它把"日志里有、数字里没有"的失败补上
            services.TryAddSingleton<CrawlerFramework.CrawlerCore.Metrics.RunFailureLedger>();

            // 429 后的整域退避在调度器内部，面板看不到在等谁、还要等多久；这份登记把它变成可查状态
            services.TryAddSingleton<CrawlerFramework.CrawlerCore.Metrics.RateLimitWaitRegistry>();
            services.TryAddSingleton<RobotsTxtParser>();
            
            // 默认仍是本地规则实现；启用 LLM 时由 AddLlmAIHelper 覆盖为装饰器实现
            services.TryAddSingleton<AIAssistedHelper>();
            services.TryAddSingleton<IAIHelper, AIAssistedHelper>();

            // AIAssistedExtractor is managed by AdvancedParser, not registered directly

            // 注册健康检查
            services.AddHealthChecks()
                .AddCheck<CrawlerHealthCheck>("crawler_health");

            return services;
        }

        /// <summary>
        /// 接入 OpenAI 兼容的大模型网关，把 IAIHelper 换成"模型优先、规则兜底"的实现。
        /// 未启用或配置不全时不做任何替换，保持本地规则行为。
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="configuration">配置根，读取 crawlerConfig:AI；为空时读 CRAWLER_AI_* 环境变量.</param>
        /// <returns>服务集合.</returns>
        public static IServiceCollection AddLlmAIHelper(this IServiceCollection services, IConfiguration? configuration = null)
        {
            return services.AddLlmAIHelperCore(ReadLlmOptions(configuration?.GetSection("crawlerConfig:" + LlmOptions.SectionName)));
        }

        /// <summary>
        /// 接入大模型网关（代码方式配置）。
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="configure">配置回调.</param>
        /// <returns>服务集合.</returns>
        public static IServiceCollection AddLlmAIHelper(this IServiceCollection services, Action<LlmOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            var options = new LlmOptions();
            configure(options);
            return services.AddLlmAIHelperCore(options);
        }

        private static IServiceCollection AddLlmAIHelperCore(this IServiceCollection services, LlmOptions options)
        {
            services.TryAddSingleton(options);

            if (!options.IsConfigured)
            {
                return services;
            }

            services.AddHttpClient(LlmAIHelper.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 5, 300));
            });

            services.Replace(ServiceDescriptor.Singleton<IAIHelper>(sp => new LlmAIHelper(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<LlmOptions>(),
                sp.GetRequiredService<AIAssistedHelper>(),
                sp.GetRequiredService<ILogger<LlmAIHelper>>())));

            return services;
        }

        private static LlmOptions ReadLlmOptions(IConfigurationSection? section)
        {
            var options = new LlmOptions();

            bool ReadBool(string key, bool fallback)
            {
                var raw = section?[key] ?? Environment.GetEnvironmentVariable("CRAWLER_AI_" + key.ToUpperInvariant());
                return bool.TryParse(raw, out var value) ? value : fallback;
            }

            int ReadInt(string key, int fallback)
            {
                var raw = section?[key] ?? Environment.GetEnvironmentVariable("CRAWLER_AI_" + key.ToUpperInvariant());
                return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
            }

            double ReadDouble(string key, double fallback)
            {
                var raw = section?[key] ?? Environment.GetEnvironmentVariable("CRAWLER_AI_" + key.ToUpperInvariant());
                return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;
            }

            string ReadString(string key) =>
                (section?[key] ?? Environment.GetEnvironmentVariable("CRAWLER_AI_" + key.ToUpperInvariant())) ?? string.Empty;

            options.Enabled = ReadBool("enabled", options.Enabled);
            options.BaseUrl = ReadString("baseUrl");
            options.Model = ReadString("model");
            options.ApiKey = ReadString("apiKey");
            options.ApiKeyEnvironmentVariable = string.IsNullOrWhiteSpace(ReadString("apiKeyEnvironmentVariable"))
                ? options.ApiKeyEnvironmentVariable
                : ReadString("apiKeyEnvironmentVariable");
            options.TimeoutSeconds = ReadInt("timeoutSeconds", options.TimeoutSeconds);
            options.MaxInputChars = ReadInt("maxInputChars", options.MaxInputChars);
            options.MaxConcurrency = ReadInt("maxConcurrency", options.MaxConcurrency);
            options.Temperature = ReadDouble("temperature", options.Temperature);
            options.MaxOutputTokens = ReadInt("maxOutputTokens", options.MaxOutputTokens);
            options.CacheEntries = ReadInt("cacheEntries", options.CacheEntries);
            options.CircuitBreakSeconds = ReadInt("circuitBreakSeconds", options.CircuitBreakSeconds);
            options.MinRuleContentChars = ReadInt("minRuleContentChars", options.MinRuleContentChars);
            options.AnalyzeStructureWithLlm = ReadBool("analyzeStructureWithLlm", options.AnalyzeStructureWithLlm);

            return options;
        }

        // 新增：添加 HttpClient 工厂

        /// <summary>
        /// 添加 HttpClient 工厂.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <returns>
        /// ///服务集合.
        /// </returns>
        public static IServiceCollection AddCrawlerHttpClient(this IServiceCollection services)
        {
            services.AddHttpClient("CrawlerClient", (provider, client) =>
            {
                // 加载配置
                var config = provider.GetService<AdvancedCrawlConfiguration>() ?? new AdvancedCrawlConfiguration();

                client.Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds);
                client.DefaultRequestHeaders.Add(
                    "User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add(
                    "Accept",
                    "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.5");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                UseCookies = false,
            });

            return services;
        }

        /// <summary>
        /// 添加存储提供程序.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="databasePath">数据库路径.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        /// <remarks>
        /// 此方法默认使用文件系统存储，避免在注册时依赖配置服务。.
        /// </remarks>
        public static IServiceCollection AddStorageProvider(this IServiceCollection services, string? databasePath = null)
        {
            // 默认使用文件系统存储，避免在注册时依赖配置服务
            return services.AddFileSystemStorage(databasePath ?? CrawlerDefaults.FileSystemDirectory);
        }

        /// <summary>
        /// 添加存储提供程序.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="baseDirectory">基础目录.</param>
        /// <returns>
        /// ///服务集合.
        /// </returns>
        /// <remarks>
        /// 此方法默认使用文件系统存储，避免在注册时依赖配置服务。.
        /// </remarks>
        public static IServiceCollection AddFileSystemStorage(this IServiceCollection services, string? baseDirectory = null)
        {
            return AddSharedStorage<FileSystemStorage>(services, provider =>
                new FileSystemStorage(baseDirectory, provider.GetRequiredService<ILogger<FileSystemStorage>>()));
        }

        /// <summary>
        /// 添加SQLite存储.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="databasePath">数据库路径.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        /// <remarks>
        /// 此方法默认使用文件系统存储，避免在注册时依赖配置服务。.
        /// </remarks>
        public static IServiceCollection AddSQLiteStorage(this IServiceCollection services, string? databasePath = null)
        {
            return AddSharedStorage<SQLiteStorage>(services, provider =>
                new SQLiteStorage(databasePath, provider.GetRequiredService<ILogger<SQLiteStorage>>()));
        }

        /// <summary>
        /// 添加MySQL存储.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="connectionString">数据库连接字符串.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        public static IServiceCollection AddMySQLStorage(this IServiceCollection services, string? connectionString = null)
        {
            return AddSharedStorage<MySQLStorage>(services, provider =>
                new MySQLStorage(connectionString, provider.GetRequiredService<ILogger<MySQLStorage>>()));
        }

        /// <summary>
        /// 添加MongoDB存储.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="connectionString">数据库连接字符串.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        public static IServiceCollection AddMongoDBStorage(this IServiceCollection services, string? connectionString = null)
        {
            return AddSharedStorage<MongoDBStorage>(services, provider =>
                new MongoDBStorage(connectionString, provider.GetRequiredService<ILogger<MongoDBStorage>>()));
        }

        /// <summary>
        /// 把同一个存储实例同时注册为 <see cref="IStorageProvider"/> 和 <see cref="IMetadataStore"/>。
        /// </summary>
        /// <remarks>
        /// 之前两种接口各 new 一个实例，导致引擎只初始化了 IStorageProvider 那一个，
        /// IMetadataStore 持有的连接从未打开，写爬取状态时必报 "Connection must be valid and open"（MySQL 实测）。
        /// </remarks>
        /// <typeparam name="TStorage">存储实现类型.</typeparam>
        /// <param name="services">服务集合.</param>
        /// <param name="factory">实例工厂.</param>
        /// <returns>服务集合.</returns>
        private static IServiceCollection AddSharedStorage<TStorage>(
            IServiceCollection services,
            Func<IServiceProvider, TStorage> factory)
            where TStorage : class, IStorageProvider, IMetadataStore
        {
            services.TryAddSingleton<TStorage>(factory);
            services.TryAddSingleton<IStorageProvider>(provider => provider.GetRequiredService<TStorage>());
            services.TryAddSingleton<IMetadataStore>(provider => provider.GetRequiredService<TStorage>());
            return services;
        }

        /// <summary>
        /// 添加下载器服务.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <param name="useProxies">是否使用代理.</param>
        /// <remarks>
        /// 此方法默认使用文件系统存储，避免在注册时依赖配置服务。.
        /// </remarks>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        public static IServiceCollection AddCrawlerDownloader(this IServiceCollection services, bool useProxies = false)
        {
            // 注册下载器相关服务
            // 代理管理器：构造参数是非泛型 ILogger?，容器里只注册了 ILogger<T>，
            // 直接 TryAddSingleton<ProxyManager>() 会一路给 null——代理被禁用、巡检复活、
            // "Added proxy" 这些日志一条都不会出现，运维只能看到 API 里的数字变了却查不到原因。
            services.TryAddSingleton<ProxyManager>(sp =>
                new ProxyManager(sp.GetService<ILogger<ProxyManager>>()));
            services.TryAddSingleton<RotatingUserAgentService>();
            
            // 确保AdvancedCrawlConfiguration已注册
            services.TryAddSingleton(_ => new AdvancedCrawlConfiguration());
            
            services.TryAddSingleton<SimpleHttpClientManager>(sp =>
            {
                var config = sp.GetRequiredService<AdvancedCrawlConfiguration>();
                return new SimpleHttpClientManager(new HttpClientManagerOptions { MaxClients = config.MaxConcurrentTasks });
            });

            // 停止会释放共享的 SimpleHttpClientManager，同进程内再次 /start 必须能拿到新的：
            // 单例本身没法"复活"，这里给下载器一个重建工厂
            services.TryAddSingleton<Func<SimpleHttpClientManager>>(sp => () =>
            {
                var config = sp.GetRequiredService<AdvancedCrawlConfiguration>();
                return new SimpleHttpClientManager(new HttpClientManagerOptions { MaxClients = config.MaxConcurrentTasks });
            });

            // robots.txt 用的客户端（拿不到可用代理时抛，由调用方按"无 robots.txt"处理）：
            // robots 也是真实请求，代理开着就不能从另一个裸客户端发出去
            services.TryAddSingleton<Func<HttpClient>>(sp => () =>
            {
                var manager = sp.GetService<ProxyManager>();
                if (manager?.ProxyUsageEnabled == true)
                {
                    var proxy = manager.GetNextProxy();
                    if (proxy != null)
                    {
                        return new HttpClient(manager.CreateHttpClientHandler(proxy), disposeHandler: true);
                    }

                    if (!manager.AllowDirectFallback)
                    {
                        throw new InvalidOperationException(
                            "代理已启用但没有可用代理，且 allowDirectFallback=false：robots.txt 不直连");
                    }
                }

                return new HttpClient();
            });

            services.TryAddSingleton<IDownloader>(provider =>
            {
                var logger = provider.GetRequiredService<ILogger<AdvancedDownloader>>();
                var config = provider.GetRequiredService<AdvancedCrawlConfiguration>();
                var httpClientManager = provider.GetRequiredService<SimpleHttpClientManager>();
                var httpClientManagerFactory = provider.GetService<Func<SimpleHttpClientManager>>();
                var userAgentService = provider.GetRequiredService<RotatingUserAgentService>();
                var proxyManager = provider.GetRequiredService<ProxyManager>();
                var errorHandlingService = provider.GetService<IErrorHandlingService>();
                var antiBotService = provider.GetService<AntiBotDetectionService>();
                var antiBotEvasionService = provider.GetService<IAntiBotEvasionService>();
                var retryStrategy = provider.GetRequiredService<AdaptiveRetryStrategy>();
                var robotsTxtParser = provider.GetService<RobotsTxtParser>();
                var metrics = provider.GetService<CrawlerMetrics>();
                var dataExporter = provider.GetService<DataExportService>();

                // 如果启用了代理，配置代理设置
                if (useProxies)
                {
                    config.ProxySettings = new ProxySettings
                    {
                        Enabled = true,
                        ProxyUrls = [], // 可以在配置中设置具体代理
                    };
                }

                // 内容块仓库必须和 BlobGarbageCollector 用同一个实例：以前这里不传，下载器就自己
                // new 一个默认根的 ContentBlobStore()，与容器里那份只是"碰巧"同路径（都取默认根）。
                // 一旦宿主显式指定了 blobs 目录，两边立刻分家 —— 下载器写 A、GC 扫 B，且扫描为空时
                // 会认为所有块都是孤儿。
                var blobStore = provider.GetService<CrawlerFramework.CrawlerEntity.Storage.ContentBlobStore>();

                var downloader = new AdvancedDownloader(
                    logger: logger,
                    config: config,
                    httpClientManager: httpClientManager,
                    userAgentService: userAgentService,
                    proxyManager: proxyManager,
                    errorHandlingService: errorHandlingService,
                    antiBotService: antiBotService,
                    antiBotEvasionService: antiBotEvasionService,
                    retryStrategy: retryStrategy,
                    robotsTxtParser: robotsTxtParser,
                    metrics: metrics,
                    dataExporter: dataExporter,
                    httpClientManagerFactory: httpClientManagerFactory,
                    blobStore: blobStore);

                // 体积上限与 RawData 策略：配置缺失时不覆盖库内默认值
                var downloadsSection = provider.GetService<IConfiguration>()
                    ?.GetSection("crawlerConfig:" + DownloadsOptionsBinder.SectionName);
                DownloadsOptionsBinder.Apply(downloader, DownloadsOptionsBinder.Read(downloadsSection));
                DownloadsOptionsBinder.LogEffective(logger, downloader);

                // 代理：useProxies 参数只是库内默认值，真正的开关在 crawlerConfig:Proxy。
                // 以前这里只有参数（而且调用方都传 false），配置写了等于没写。
                var proxySection = provider.GetService<IConfiguration>()
                    ?.GetSection("crawlerConfig:" + ProxyOptionsBinder.SectionName);
                var proxyOptions = ProxyOptionsBinder.Read(proxySection);
                ProxyOptionsBinder.Apply(downloader, proxyManager, proxyOptions);
                if (proxyOptions != null)
                {
                    ProxyOptionsBinder.LogEffective(logger, proxyOptions, proxyManager.GetAllProxies().Count);
                }

                return downloader;
            });

            // 注册 HttpClient
            services.AddHttpClient();

            return services;
        }

        /// <summary>
        /// 添加解析器服务.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        /// <remarks>
        /// 此方法默认使用文件系统存储，避免在注册时依赖配置服务。.
        /// </remarks>
        public static IServiceCollection AddCrawlerParser(this IServiceCollection services)
        {
            // 命中率统计默认注册：选择器没启用时它只是个空对象，
            // 但"自适应选择器到底救回多少"必须有地方可查，不能只留在日志里
            services.TryAddSingleton<CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics>();

            // 薄正文诊断：minContentLength 以前只有配置项和校验器，没人读它，
            // 所以"正文太短"这件事在系统里从未发生过。注册成单例，解析器解析完正文后自己记。
            services.TryAddSingleton<CrawlerFramework.CrawlerEntity.Diagnostics.ThinContentDiagnostics>();

            // 字段抽取默认关闭：只有配置里 enabled=true 才挂提取器，
            // 指纹存储也按需创建，不为不用这个能力的部署多写一个文件
            services.TryAddSingleton<IParser>(sp =>
            {
                var config = ReadSelectorExtraction(
                    sp.GetService<IConfiguration>()?.GetSection("crawlerConfig:Parsing:SelectorExtraction"));

                ISelectorFingerprintStore? store = null;
                if (config?.Enabled == true && config.Rules.Count > 0)
                {
                    store = new FileSelectorFingerprintStore(
                        config.FingerprintPath,
                        config.MaxFingerprints,
                        sp.GetRequiredService<ILogger<FileSelectorFingerprintStore>>());
                }

                return new AdvancedParser(
                    sp.GetRequiredService<ILogger<AdvancedParser>>(),
                    sp.GetService<IAIHelper>(),
                    sp.GetService<CrawlerMetrics>(),
                    config,
                    store,
                    sp.GetService<CrawlerFramework.CrawlerEntity.Diagnostics.SelectorHitDiagnostics>(),
                    ReadMinContentLength(sp.GetService<IConfiguration>()),
                    sp.GetService<CrawlerFramework.CrawlerEntity.Diagnostics.ThinContentDiagnostics>());
            });

            return services;
        }

        /// <summary>
        /// 读 <c>crawlerConfig:DataProcessing:minContentLength</c>.
        /// </summary>
        /// <remarks>
        /// 走 IConfiguration 而不是 IConfigService：解析器单例的工厂早于配置服务初始化。
        /// 缺失/写错时返回 0（= 不判）：宁可少一条观测，也不要用 100 这种默认值替用户做决定——
        /// 一个全局默认阈值会把列表型站点整站标成"薄正文"，那种噪音比没有诊断更糟。
        /// </remarks>
        /// <param name="configuration">应用配置.</param>
        /// <returns>阈值；读不到时 0.</returns>
        private static int ReadMinContentLength(IConfiguration? configuration)
        {
            var raw = configuration?.GetSection("crawlerConfig:DataProcessing")["minContentLength"];
            return int.TryParse(raw, out var value) && value > 0 ? value : 0;
        }

        /// <summary>
        /// 读取字段抽取配置.
        /// </summary>
        /// <param name="section">配置节点.</param>
        /// <returns>配置；节点不存在时返回 null.</returns>
        private static SelectorExtractionConfig? ReadSelectorExtraction(IConfigurationSection? section)
        {
            if (section == null || !section.Exists())
            {
                return null;
            }

            var config = new SelectorExtractionConfig
            {
                Enabled = bool.TryParse(section["Enabled"], out var enabled) && enabled,
                Adaptive = !bool.TryParse(section["Adaptive"], out var adaptive) || adaptive,
                MinScore = double.TryParse(section["MinScore"], out var minScore) ? minScore : 0.55,
                // 默认开启；只有显式写 false 才关（配置漏写不能把"防错数据"的校验关掉）
                ValidateRescuedText = !bool.TryParse(section["ValidateRescuedText"], out var validateRescued) || validateRescued,
                FingerprintPath = section["FingerprintPath"] is { Length: > 0 } path ? path : "metadata/selector_fingerprints.json",
                MaxFingerprints = int.TryParse(section["MaxFingerprints"], out var max) ? max : 5000,
            };

            foreach (var ruleSection in section.GetSection("Rules").GetChildren())
            {
                var name = ruleSection["Name"];
                var xpath = ruleSection["XPath"];
                var css = ruleSection["Css"];

                // 只填 css 的规则也是合法规则：以前这里要求 xpath 非空，
                // 纯 CSS 规则会被静默丢掉，页面表现就是"配了选择器却一条统计都没有"
                if (string.IsNullOrWhiteSpace(name) ||
                    (string.IsNullOrWhiteSpace(xpath) && string.IsNullOrWhiteSpace(css)))
                {
                    continue;
                }

                config.Rules.Add(new SelectorFieldRule
                {
                    Name = name,
                    XPath = xpath ?? string.Empty,
                    Css = css,
                    Attribute = ruleSection["Attribute"],
                    Multiple = bool.TryParse(ruleSection["Multiple"], out var multiple) && multiple,
                });
            }

            return config;
        }

        /// <summary>
        /// 添加调度器服务.
        /// </summary>
        /// <param name="services">服务集合.</param>
        /// <returns>
        /// /// 服务集合.
        /// </returns>
        /// <remarks>
        /// 此方法默认使用文件系统存储，避免在注册时依赖配置服务。.
        /// </remarks>
        public static IServiceCollection AddCrawlerScheduler(this IServiceCollection services, string? stateFilePath = null)
        {
            services.TryAddSingleton<IScheduler>(provider =>
            {
                var scheduler = new PriorityScheduler(
                    provider.GetRequiredService<IUrlFilter>(),
                    provider.GetRequiredService<IDomainDelayManager>(),
                    provider.GetRequiredService<ILogger<PriorityScheduler>>());

                // 指定快照路径后，重启会跳过上次已完成的 URL
                scheduler.StateFilePath = stateFilePath;
                return scheduler;
            });

            return services;
        }

        /// <summary>
        /// 从配置节读取每域名请求间隔，未配置或格式错误时返回 null（交由调用方走兜底值）.
        /// </summary>
        /// <param name="basicSection">crawlerConfig:Basic 配置节.</param>
        /// <returns>请求间隔，缺失时返回 null.</returns>
        private static TimeSpan? ReadRequestDelay(IConfigurationSection? basicSection)
        {
            var raw = basicSection?["requestDelay"];
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var delay))
            {
                return delay;
            }

            // 也接受纯毫秒数写法，例如 "500"
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
            {
                return TimeSpan.FromMilliseconds(ms);
            }

            return null;
        }

        /// <summary>
        /// 从配置节读取每域名并发上限，未配置或格式错误时返回 null.
        /// </summary>
        /// <param name="basicSection">crawlerConfig:Basic 配置节.</param>
        /// <returns>并发上限，缺失时返回 null.</returns>
        private static int? ReadPerDomainConcurrency(IConfigurationSection? basicSection)
        {
            var raw = basicSection?["perDomainMaxConcurrency"];
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var concurrency)
                ? concurrency
                : null;
        }

        /// <summary>
        /// 从配置节读取封禁驱动退避参数，缺失的键沿用默认值.
        /// </summary>
        /// <param name="section">crawlerConfig:AntiBot:BlockBackoff 配置节.</param>
        /// <returns>退避配置；整节缺失时返回 null，表示沿用库内默认值.</returns>
        private static BlockBackoffConfig? ReadBlockBackoff(IConfigurationSection? section)
        {
            if (section == null || !section.Exists())
            {
                return null;
            }

            var config = new BlockBackoffConfig();

            if (bool.TryParse(section["enabled"], out var enabled))
            {
                config.Enabled = enabled;
            }

            if (double.TryParse(section["baseCooldownSeconds"], NumberStyles.Float, CultureInfo.InvariantCulture, out var baseSeconds))
            {
                config.BaseCooldownSeconds = baseSeconds;
            }

            if (double.TryParse(section["maxCooldownSeconds"], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxSeconds))
            {
                config.MaxCooldownSeconds = maxSeconds;
            }

            if (double.TryParse(section["multiplier"], NumberStyles.Float, CultureInfo.InvariantCulture, out var multiplier))
            {
                config.Multiplier = multiplier;
            }

            if (int.TryParse(section["recoverAfterSuccesses"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var recover))
            {
                config.RecoverAfterSuccesses = recover;
            }

            return config;
        }
    }
}