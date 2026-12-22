// <copyright file="JsonConfigService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Configuration
{
    using System;
    using System.IO;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;
    using Consul;
    using CrawlerFramework.CrawlerCore.Security;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Logging.Abstractions;

    /// <summary>
    /// JSON配置服务实现，用于从JSON文件加载和保存配置.
    /// </summary>
    public class JsonConfigService : IConfigService
    {
        /// <summary>
        /// 内部 ILogger 实例.
        /// </summary>
        private readonly ILogger<JsonConfigService> logger;

        /// <summary>
        /// 内部 IConfigValidator 实例.
        /// </summary>
        private readonly IConfigValidator validator;

        /// <summary>
        /// 内部 ISecurityService 实例，用于敏感数据加密解密.
        /// </summary>
        private readonly ISecurityService securityService;

        /// <summary>
        /// 内部默认配置文件路径.
        /// </summary>
        private readonly string defaultConfigPath;

        /// <summary>
        /// 内部 JSON 反序列化选项.
        /// </summary>
        private readonly JsonSerializerOptions deserializeOptions = new ()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };

        /// <summary>
        /// 内部 JSON 序列化选项.
        /// </summary>
        private readonly JsonSerializerOptions serializeOptions = new ()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        /// <summary>
        /// 写文件时用的序列化选项：camelCase（与样例 appsettings 一致），且不写 null 值.
        /// </summary>
        /// <remarks>
        /// 不写 null 是 15.38 的直接推论：int/bool 属性的 null 读回来会抛 JsonException，
        /// 而写文件的人不该顺手制造下一轮启动要处理的东西。
        /// </remarks>
        private readonly JsonSerializerOptions fileWriteOptions = new ()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        /// <summary>
        /// 落盘时的排版选项（缩进，方便人直接改；不改大小写，键名已经在合并时定好了）.
        /// </summary>
        private readonly JsonSerializerOptions indentedOptions = new ()
        {
            WriteIndented = true,
        };

        /// <summary>
        /// 内部 AppCrawlerConfig 实例.
        /// </summary>
        private AppCrawlerConfig currentConfig = new ();

        /// <summary>
        /// 配置文件监听器；保留字段引用，避免被 GC 回收后监听失效.
        /// </summary>
        private FileSystemWatcher? configWatcher;

        /// <summary>
        /// Initializes a new instance of the <see cref="JsonConfigService"/> class.
        /// 初始化 <see cref="JsonConfigService"/> 类的新实例.
        /// </summary>
        /// <param name="logger">日志记录器实例（可选）.</param>
        /// <param name="validator">配置验证器实例（可选）.</param>
        /// <param name="securityService">安全服务实例（可选）.</param>
        /// <param name="defaultConfigPath">默认配置文件路径（可选，默认为appsettings.json）.</param>
        /// <param name="initialConfig">已经加载好的配置（可选）：宿主启动时会把这份直接当当前配置，避免"文件读了但没用上"。</param>
        public JsonConfigService(
            ILogger<JsonConfigService>? logger,
            IConfigValidator? validator,
            ISecurityService? securityService,
            string defaultConfigPath = "appsettings.json",
            AppCrawlerConfig? initialConfig = null)
        {
            this.logger = logger ?? NullLogger<JsonConfigService>.Instance;
            this.validator = validator ?? new ConfigValidator();

            // 未注入安全服务时使用静默日志，避免为空日志工厂付出创建开销
            this.securityService = securityService ?? new AesSecurityService(NullLogger<AesSecurityService>.Instance);
            this.defaultConfigPath = defaultConfigPath;

            // 启动时已经同步读过一份配置的，别让它白读：ConfigServiceFactory 之前建新实例时
            // 把加载结果丢了，GetCurrentConfig() 于是整进程返回默认值（/api/config 全是默认值）
            this.currentConfig = initialConfig ?? new AppCrawlerConfig();
        }

        /// <summary>
        /// 配置改变事件
        /// </summary>
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged = null;

        /// <summary>
        /// 异步加载配置文件.
        /// </summary>
        /// <param name="configPath">配置文件路径（可选）.</param>
        /// <returns>应用爬虫配置.</returns>
        public async Task<AppCrawlerConfig> LoadConfigAsync(string? configPath = null)
        {
            var path = configPath ?? this.defaultConfigPath;

            try
            {
                if (!File.Exists(path))
                {
                    this.logger.LogWarning("Config file not found at {Path}, creating default config", path);
                    this.currentConfig = CreateDefaultConfig();
                    await this.SaveConfigAsync(this.currentConfig, path);
                    return this.currentConfig;
                }

                var json = await File.ReadAllTextAsync(path);

                // 先把 null 属性摘掉：System.Text.Json 对 int/bool 属性的 null 会抛 JsonException，
                // 而下面的 catch 会把"一个键写成 null"当成"整个文件坏了"退回默认配置，
                // 于是用户写的所有值一起丢失（见 JsonNullTolerance 的注释）
                json = JsonNullTolerance.StripNulls(json, out var nullKeys);
                if (nullKeys.Count > 0)
                {
                    this.logger.LogWarning(
                        "配置 {Path} 里 {Count} 个键为 null，按“未配置”处理（走默认值）：{Keys}",
                        path,
                        nullKeys.Count,
                        string.Join("、", nullKeys));
                }

                var config = JsonSerializer.Deserialize<AppCrawlerConfig>(json, this.deserializeOptions);

                if (config == null)
                {
                    this.logger.LogError("Failed to deserialize config, creating default config");
                    this.currentConfig = CreateDefaultConfig();
                    return this.currentConfig;
                }

                // 验证配置
                var validationResult = this.validator.Validate(config);
                if (!validationResult.IsValid)
                {
                    this.logger.LogError("Config validation failed: {Errors}", string.Join(", ", validationResult.Errors));
                    this.currentConfig = CreateDefaultConfig();
                    return this.currentConfig;
                }

                // 记录警告
                foreach (var warning in validationResult.Warnings)
                {
                    this.logger.LogWarning("Config warning: {Warning}", warning);
                }

                // 解密敏感数据
                await this.DecryptSensitiveDataAsync(config);

                this.currentConfig = config;
                this.logger.LogInformation("Config loaded and validated successfully from {Path}", path);

                return this.currentConfig;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to load config from {Path}", path);
                this.currentConfig = CreateDefaultConfig();
                return this.currentConfig;
            }
        }

        /// <summary>
        /// 异步保存配置文件.
        /// </summary>
        /// <param name="config">应用爬虫配置.</param>
        /// <param name="configPath">配置文件路径（可选）.</param>
        /// <returns>任务.</returns>
        public async Task SaveConfigAsync(AppCrawlerConfig config, string? configPath = null)
        {
            var path = configPath ?? this.defaultConfigPath;

            try
            {
                // 验证配置
                var validationResult = this.validator.Validate(config);
                if (!validationResult.IsValid)
                {
                    this.logger.LogError("Config validation failed, cannot save invalid config: {Errors}", string.Join(", ", validationResult.Errors));
                    throw new InvalidOperationException($"Invalid configuration: {string.Join(", ", validationResult.Errors)}");
                }

                // 记录警告
                foreach (var warning in validationResult.Warnings)
                {
                    this.logger.LogWarning("Config warning: {Warning}", warning);
                }

                var oldConfig = this.currentConfig;
                this.currentConfig = config;

                // 创建配置副本并加密敏感数据
                var configToSave = this.CloneConfig(config);
                await this.EncryptSensitiveDataAsync(configToSave);

                await this.WriteConfigFileAsync(path, configToSave);

                this.logger.LogInformation("Config saved successfully to {Path}", path);

                // 触发配置改变事件
                this.ConfigChanged?.Invoke(this, new ConfigChangedEventArgs
                {
                    OldConfig = oldConfig,
                    NewConfig = config,
                });
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to save config to {Path}", path);
                throw;
            }
        }

        /// <summary>
        /// 获取当前配置.
        /// </summary>
        /// <returns>应用爬虫配置.</returns>
        public AppCrawlerConfig GetCurrentConfig()
        {
            return this.currentConfig ?? CreateDefaultConfig();
        }

        /// <summary>
        /// 监视配置文件变化，当文件发生修改时自动重新加载配置.
        /// </summary>
        /// <param name="configPath">配置文件路径（可选，默认为默认配置文件路径）.</param>
        public void WatchConfigFile(string? configPath = null)
        {
            var path = configPath ?? this.defaultConfigPath;

            // 裸文件名（默认的 "appsettings.json"）在 Windows 下 GetDirectoryName 返回空串而不是 null，
            // 直接塞给 FileSystemWatcher 会抛 FileNotFoundException("Error reading the  directory")，
            // 而这个方法是在 DI 里解析 IConfigService 时调用的——异常会一路冒到控制器构造，整个站点 500。
            // 这里统一解析成绝对路径，目录拿不到就只告警、不监听。
            var fullPath = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(fullPath);

            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                this.logger.LogWarning(
                    "跳过配置文件监听：目录不存在（配置路径 {Path}）。配置仍可正常读写，只是不会热加载。",
                    fullPath);
                return;
            }

            try
            {
                var watcher = new FileSystemWatcher
                {
                    Path = directory,
                    Filter = Path.GetFileName(fullPath),
                    NotifyFilter = NotifyFilters.LastWrite,
                };

                watcher.Changed += async (sender, e) =>
                {
                    this.logger.LogInformation("Config file changed, reloading...");
                    await Task.Delay(500); // 等待文件写入完成
                    await this.LoadConfigAsync(fullPath);
                };

                watcher.EnableRaisingEvents = true;

                // 必须留一个引用：FileSystemWatcher 被 GC 回收后监听就悄悄停了，之前只在局部变量里
                this.configWatcher = watcher;
                this.logger.LogInformation("Started watching config file: {Path}", fullPath);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                this.logger.LogWarning(ex, "无法监听配置文件 {Path}，配置变更需要重启才能生效", fullPath);
            }
        }

        /// <summary>
        /// 创建默认配置.
        /// </summary>
        /// <returns>应用爬虫配置.</returns>
        private static AppCrawlerConfig CreateDefaultConfig()
        {
            return new AppCrawlerConfig
            {
                CrawlerConfig = new CrawlerConfigSection(),
            };
        }

        /// <summary>
        /// 把公共配置写回文件：只覆盖我们建模的那几个键，文件里的其它段原样保留.
        /// </summary>
        /// <param name="path">配置文件路径.</param>
        /// <param name="config">要写入的配置（已加密敏感字段）.</param>
        /// <returns>任务.</returns>
        /// <remarks>
        /// <para>不能整份覆盖：appsettings.json 里还有 <c>Monitor</c>（<c>ApiToken</c>，写接口的令牌）和
        /// <c>Logging:File</c>（滚动日志），它们不在 <see cref="AppCrawlerConfig"/> 里。以前这里
        /// <c>Serialize(new { CrawlerConfig, Logging, AllowedHosts })</c> 直接覆盖整份文件，
        /// 一次"保存配置"就把 API 令牌和文件日志配置抹掉了——令牌没了等于鉴权静默关闭。</para>
        /// <para><c>Logging</c> 只建模了 <c>LogLevel</c>，所以按对象递归合并，<c>File</c> 段跟着留下。</para>
        /// <para>先写 <c>.tmp</c> 再改名：中途失败不会留下半份 appsettings（那会被下一次启动当成"文件坏了"退回默认）。</para>
        /// <para>读不懂的旧文件（根不是对象 / 不是合法 JSON）直接拒绝写：覆盖一份我们看不懂的配置，
        /// 等于替用户删东西。</para>
        /// </remarks>
        private async Task WriteConfigFileAsync(string path, AppCrawlerConfig config)
        {
            var root = new JsonObject();

            if (File.Exists(path))
            {
                var existingText = await File.ReadAllTextAsync(path);
                if (!string.IsNullOrWhiteSpace(existingText))
                {
                    root = JsonNode.Parse(existingText) as JsonObject
                        ?? throw new InvalidOperationException($"配置文件 {path} 的根不是 JSON 对象，拒绝覆盖");
                }
            }

            var ours = JsonSerializer.SerializeToNode(
                new { config.CrawlerConfig, config.Logging, config.AllowedHosts },
                this.fileWriteOptions) as JsonObject
                ?? throw new InvalidOperationException("配置序列化结果不是 JSON 对象");

            MergeInto(root, ours);

            var tempPath = path + ".tmp";
            await File.WriteAllTextAsync(tempPath, root.ToJsonString(this.indentedOptions));
            File.Move(tempPath, path, overwrite: true);
        }

        /// <summary>
        /// 把 <paramref name="source"/> 递归合并进 <paramref name="target"/>：都是对象就往下走，否则整键替换.
        /// </summary>
        /// <param name="target">目标（保留原有键与顺序）.</param>
        /// <param name="source">要写入的值.</param>
        /// <remarks>
        /// 键名按**忽略大小写**匹配，并保留文件里原有的写法。样例 appsettings 的
        /// <c>crawlerConfig</c> 内层是 PascalCase（<c>Basic</c> / <c>Storage</c> / <c>Downloads</c>），
        /// 而这个类序列化出来是 camelCase；如果按字面匹配，文件里就会同时出现 <c>Downloads</c> 和
        /// <c>downloads</c> 两份（IConfiguration 读的时候不分大小写、后写的赢，但文件本身已经脏了，
        /// 严格的 JSON 工具甚至会拒绝解析）。
        /// </remarks>
        private static void MergeInto(JsonObject target, JsonObject source)
        {
            foreach (var key in source.Select(p => p.Key).ToList())
            {
                var incoming = source[key];
                var existingKey = target
                    .Select(p => p.Key)
                    .FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

                if (existingKey != null)
                {
                    if (target[existingKey] is JsonObject existing && incoming is JsonObject incomingObject)
                    {
                        MergeInto(existing, incomingObject);
                        continue;
                    }

                    // 保留原有键名与位置，只换值
                    target[existingKey] = incoming?.DeepClone();
                    continue;
                }

                // 节点已有父级，直接挂会抛，必须克隆
                target[key] = incoming?.DeepClone();
            }
        }

        /// <summary>
        /// 克隆配置对象，避免修改原始配置.
        /// </summary>
        /// <param name="config">要克隆的配置对象.</param>
        /// <returns>克隆后的配置对象.</returns>
        private AppCrawlerConfig CloneConfig(AppCrawlerConfig config)
        {
            var json = JsonSerializer.Serialize(config, this.serializeOptions);
            return JsonSerializer.Deserialize<AppCrawlerConfig>(json, this.deserializeOptions) ?? CreateDefaultConfig();
        }

        /// <summary>
        /// 异步加密配置中的敏感数据.
        /// </summary>
        /// <param name="config">要加密的配置对象.</param>
        /// <returns>任务.</returns>
        private async Task EncryptSensitiveDataAsync(AppCrawlerConfig config)
        {
            if (config?.CrawlerConfig?.Proxy == null)
            {
                return;
            }

            // 加密代理URL
            if (config.CrawlerConfig.Proxy.ProxyUrls != null && config.CrawlerConfig.Proxy.ProxyUrls.Length > 0)
            {
                config.CrawlerConfig.Proxy.EncryptedProxyUrls = await this.securityService.EncryptArrayAsync(config.CrawlerConfig.Proxy.ProxyUrls);
                config.CrawlerConfig.Proxy.ProxyUrls = [];
            }
        }

        /// <summary>
        /// 异步解密配置中的敏感数据.
        /// </summary>
        /// <param name="config">要解密的配置对象.</param>
        /// <returns>任务.</returns>
        private async Task DecryptSensitiveDataAsync(AppCrawlerConfig config)
        {
            if (config?.CrawlerConfig?.Proxy == null)
            {
                return;
            }

            // 解密代理URL
            if (config.CrawlerConfig.Proxy.EncryptedProxyUrls != null && config.CrawlerConfig.Proxy.EncryptedProxyUrls.Length > 0)
            {
                config.CrawlerConfig.Proxy.ProxyUrls = await this.securityService.DecryptArrayAsync(config.CrawlerConfig.Proxy.EncryptedProxyUrls);
            }
        }
    }
}