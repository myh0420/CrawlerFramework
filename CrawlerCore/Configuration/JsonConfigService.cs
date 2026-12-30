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
        /// 本进程最后一次"读到/写到"磁盘时那份文件的版本号.
        /// </summary>
        /// <remarks>
        /// 用来区分"文件被我自己改的"和"文件被别的入口改的"：前者不需要重载，
        /// 后者必须先重载再让人继续改，否则他提交的是基于旧快照的整份配置，会把对方的改动抹掉。
        /// </remarks>
        private string lastFileRevision;

        /// <summary>
        /// 上一次重载失败的原因；成功后清空.
        /// </summary>
        private string? lastReloadError;

        /// <summary>
        /// 上一次保存时，因为原文件不是合法 JSON 而做过的备份路径；没有备份则为 null.
        /// </summary>
        private string? lastBrokenBackupPath;

        /// <summary>
        /// 上一次"恢复默认"之前留下的备份路径；撤回成功后清空.
        /// </summary>
        private string? lastResetBackupPath;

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

            // 构造时先记一下文件现有版本：宿主传来的 initialConfig 就是从这份文件读的，
            // 不记的话第一次 SyncWithDiskAsync 会以为"文件被改了"、白重载一次
            this.lastFileRevision = ConfigFileRevision.Compute(Path.GetFullPath(this.defaultConfigPath));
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
        /// <remarks>
        /// 启动路径的语义：读不出来就退回默认配置，好让进程能跑起来。
        /// 运行期要的是另一套语义（保留上一份好配置），那条路走 <see cref="TryReloadAsync"/>。
        /// </remarks>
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

                var parsed = await this.ParseConfigFileAsync(path);

                foreach (var warning in parsed.Warnings)
                {
                    this.logger.LogWarning("Config warning: {Warning}", warning);
                }

                if (parsed.Config == null)
                {
                    this.logger.LogError(
                        "Failed to load config, creating default config: {Errors}",
                        string.Join("; ", parsed.Errors));
                    this.currentConfig = CreateDefaultConfig();
                    return this.currentConfig;
                }

                this.currentConfig = parsed.Config;
                this.logger.LogInformation("Config loaded and validated successfully from {Path}", path);

                return this.currentConfig;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to load config from {Path}", path);
                this.currentConfig = CreateDefaultConfig();
                return this.currentConfig;
            }
            finally
            {
                // 无论这次读成功还是退回默认，都把"我看到的那一份"记成磁盘现状：
                // 不记的话下一次 SyncWithDiskAsync 会重复读同一个文件
                this.lastFileRevision = ConfigFileRevision.Compute(Path.GetFullPath(path));
            }
        }

        /// <summary>
        /// 从磁盘重新加载一次，读不出来就继续用当前这份.
        /// </summary>
        /// <returns>加载结果；失败时 <see cref="ConfigReloadResult.KeptPreviousConfig"/> 为 true.</returns>
        /// <remarks>
        /// <para>这是运行期唯一该用的重载入口。以前所有重载都走 <see cref="LoadConfigAsync"/>，而它是"读不出来就退回默认"，
        /// 于是：用户手改 appsettings.json 少写一个逗号 → 文件监听触发重载 → 内存里的配置被换成默认值（字段抽取规则全没了）
        /// → 页面点「从文件重载」还回 <c>200 已重新载入</c> → 用户再点保存，默认值就写回文件，原来那份彻底没了。</para>
        /// <para>现在读失败一律保留当前配置，并把原因带回去；<see cref="LastReloadError"/> 让页面能显示"文件当前是坏的"。</para>
        /// </remarks>
        public async Task<ConfigReloadResult> TryReloadAsync()
        {
            var fullPath = Path.GetFullPath(this.defaultConfigPath);
            var revision = ConfigFileRevision.Compute(fullPath);

            ParsedConfigFile parsed;
            try
            {
                parsed = await this.ParseConfigFileAsync(this.defaultConfigPath).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                this.logger.LogError(ex, "重新加载配置失败（文件读不了），继续使用当前配置");
                this.lastFileRevision = revision;
                this.lastReloadError = $"配置文件读不了：{ex.Message}";
                return new ConfigReloadResult
                {
                    Success = false,
                    KeptPreviousConfig = true,
                    Errors = [this.lastReloadError],
                    Revision = revision,
                };
            }

            if (parsed.Config == null)
            {
                var errors = parsed.Errors.Count > 0 ? parsed.Errors : (IReadOnlyList<string>)["配置文件里读不出有效配置"];

                // 关键：这里不动 this.currentConfig。文件是坏的，手上这份才是能跑的
                this.lastFileRevision = revision; // 记住"这一版坏了"，别让每次 GET 都重读同一个坏文件
                this.lastReloadError = string.Join("；", errors);

                this.logger.LogError(
                    "配置重新加载失败，继续使用当前配置（可能是手改文件写错了）：{Errors}",
                    this.lastReloadError);

                return new ConfigReloadResult
                {
                    Success = false,
                    KeptPreviousConfig = true,
                    Errors = errors,
                    Warnings = parsed.Warnings,
                    Revision = revision,
                };
            }

            var oldConfig = this.currentConfig;
            this.currentConfig = parsed.Config;
            this.lastFileRevision = revision;
            this.lastReloadError = null;

            var changedSections = BuildChangedSections(oldConfig, parsed.Config);

            this.logger.LogInformation(
                "配置已从 {Path} 重新加载（版本 {Revision}，变化节点：{Sections}）",
                fullPath,
                revision,
                changedSections.Count > 0 ? string.Join("、", changedSections) : "无");

            this.ConfigChanged?.Invoke(this, new ConfigChangedEventArgs
            {
                OldConfig = oldConfig,
                NewConfig = this.currentConfig,
            });

            return new ConfigReloadResult
            {
                Success = true,
                KeptPreviousConfig = false,
                Warnings = parsed.Warnings,
                Revision = revision,
                ChangedSections = changedSections,
            };
        }

        /// <summary>
        /// 比较两份配置，指出哪些节真的变了（用于"从文件重载"之后告诉用户改动了什么）.
        /// </summary>
        /// <remarks>
        /// <para>以前重载成功只回一句"已从配置文件重新载入"：用户改完文件点一下，不知道到底生效了没有，
        /// 也不知道是不是只改了一处、别处是不是也被顺带改了。逐节比较给的就是这个答案。</para>
        /// <para>粒度按配置页的标签页来分（Basic/Domains/Performance/…），用户能直接对上"是哪一页"。</para>
        /// <para>只比节不比字段：字段级 diff 在页面上没法消化，节级已经足够回答"我这次改的东西进去了吗"。</para>
        /// </remarks>
        /// <param name="before">重载前的配置；为 null 时不做比较.</param>
        /// <param name="after">重载后的配置.</param>
        /// <returns>发生变化的节名列表，没变化时为空.</returns>
        private static IReadOnlyList<string> BuildChangedSections(AppCrawlerConfig? before, AppCrawlerConfig after)
        {
            if (before == null)
            {
                return [];
            }

            var sections = new List<string>();
            var b = before.CrawlerConfig;
            var a = after.CrawlerConfig;

            void Compare(string name, object? left, object? right)
            {
                if (!JsonEquals(left, right))
                {
                    sections.Add(name);
                }
            }

            Compare("Basic", b?.Basic, a?.Basic);
            Compare("Domains", b?.Domains, a?.Domains);
            Compare("Performance", b?.Performance, a?.Performance);
            Compare("AntiBot", b?.AntiBot, a?.AntiBot);
            Compare("Proxy", b?.Proxy, a?.Proxy);
            Compare("Storage", b?.Storage, a?.Storage);
            Compare("Monitoring", b?.Monitoring, a?.Monitoring);
            Compare("DataProcessing", b?.DataProcessing, a?.DataProcessing);
            Compare("Seeds", b?.Seeds, a?.Seeds);
            Compare("Parsing", b?.Parsing, a?.Parsing);
            Compare("downloads", b?.Downloads, a?.Downloads);

            // 顶层还有两节不在 CrawlerConfig 里，但它们也会被重载改掉（日志级别、白名单主机）
            Compare("Logging", before.Logging, after.Logging);
            Compare("AllowedHosts", before.AllowedHosts, after.AllowedHosts);

            // Session / Headless / AI 三节在配置文件里存在，但没有建模进 CrawlerConfigSection
            //（它们由运行期的高级配置对象管），所以这里没有可比的字段——别假装能报出它们的变化

            return sections;
        }

        /// <summary>
        /// 用 JSON 序列化结果比较两个对象是否等价.
        /// </summary>
        /// <param name="left">左值.</param>
        /// <param name="right">右值.</param>
        /// <returns>等价为 true.</returns>
        /// <remarks>
        /// 不用 <c>Equals</c>：这些配置类是引用类型、没重写 Equals，直接比永远是 false。
        /// 也不用反射逐属性比：配置里含集合与中文字符串，序列化比较更省心；
        /// 两份对象都是刚读出来的，不含时间戳之类会自己变的值。
        /// </remarks>
        private static bool JsonEquals(object? left, object? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null)
            {
                return false;
            }

            var leftJson = JsonSerializer.Serialize(left);
            var rightJson = JsonSerializer.Serialize(right);

            return string.Equals(leftJson, rightJson, StringComparison.Ordinal);
        }

        /// <summary>
        /// 读出并校验配置文件；读不出来时 <see cref="ParsedConfigFile.Config"/> 为 null，原因在 <see cref="ParsedConfigFile.Errors"/>.
        /// </summary>
        /// <param name="path">配置文件路径.</param>
        /// <returns>解析结果.</returns>
        private async Task<ParsedConfigFile> ParseConfigFileAsync(string path)
        {
            var result = new ParsedConfigFile();

            var json = await File.ReadAllTextAsync(path);

            AppCrawlerConfig? config;
            try
            {
                // 先把 null 属性摘掉：System.Text.Json 对 int/bool 属性的 null 会抛 JsonException，
                // 而调用方会把"一个键写成 null"当成"整个文件坏了"，于是用户写的所有值一起丢失
                // （见 JsonNullTolerance 的注释）。
                // 注意 StripNulls 自身在 JSON 语法错时会抛 JsonReaderException，所以它必须在 try 里——
                // 放外面的话"少一个逗号"会绕过这里的错误收集，直接冒到调用方
                json = JsonNullTolerance.StripNulls(json, out var nullKeys);
                if (nullKeys.Count > 0)
                {
                    result.Warnings.Add(
                        $"配置 {path} 里 {nullKeys.Count} 个键为 null，按“未配置”处理（走默认值）：{string.Join("、", nullKeys)}");
                }

                config = JsonSerializer.Deserialize<AppCrawlerConfig>(json, this.deserializeOptions);
            }
            catch (JsonException ex)
            {
                result.Errors.Add($"JSON 解析失败（{path}）：{ex.Message}");
                return result;
            }

            if (config == null)
            {
                result.Errors.Add($"JSON 解析结果为空（{path}）");
                return result;
            }

            var validationResult = this.validator.Validate(config);
            result.Warnings.AddRange(validationResult.Warnings);

            if (!validationResult.IsValid)
            {
                result.Errors.AddRange(validationResult.Errors);
                return result;
            }

            // 解密敏感数据
            await this.DecryptSensitiveDataAsync(config).ConfigureAwait(false);

            result.Config = config;
            return result;
        }

        /// <summary>
        /// 单个配置文件的解析结果.
        /// </summary>
        internal sealed class ParsedConfigFile
        {
            /// <summary>
            /// Gets or sets 解析成功时的配置；失败时为 null.
            /// </summary>
            public AppCrawlerConfig? Config { get; set; }

            /// <summary>
            /// Gets 失败原因.
            /// </summary>
            public List<string> Errors { get; } = [];

            /// <summary>
            /// Gets 提示（校验警告、null 键等）.
            /// </summary>
            public List<string> Warnings { get; } = [];
        }

        /// <summary>
        /// 把配置恢复成出厂默认，恢复前先原样备份现有文件.
        /// </summary>
        /// <returns>恢复结果，<see cref="ConfigReloadResult.BackupPath"/> 为恢复之前的原文备份.</returns>
        /// <remarks>
        /// <para>"恢复默认"是页面底下一个灰色按钮，点下去却会一次抹掉字段抽取规则、域名白名单、
        /// 代理列表、种子网址——这些都在别的标签页里，用户在「基础」页点它时根本想不到。
        /// 备份失败时**不执行恢复**：宁可他这次点不成，也不能让原文件没了还继续写。</para>
        /// <para>写回走 <see cref="SaveConfigAsync"/>，所以 <c>Monitor.ApiToken</c> 与 <c>Logging:File</c>
        /// 这些不在 <see cref="AppCrawlerConfig"/> 里的键照旧被保留，点和令牌都不会被恢复默认抹掉。</para>
        /// </remarks>
        public async Task<ConfigReloadResult> ResetToDefaultAsync()
        {
            var path = this.defaultConfigPath;
            string? backupPath = null;

            try
            {
                if (File.Exists(path))
                {
                    backupPath = BuildBackupPath(path, "reset");
                    File.Copy(path, backupPath, overwrite: false);

                    this.logger.LogInformation("恢复默认前已备份现有配置到 {Backup}", backupPath);
                }
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "恢复默认前备份失败，已中止");

                return new ConfigReloadResult
                {
                    Success = false,
                    KeptPreviousConfig = true,
                    Errors = [$"备份现有配置失败，已中止恢复默认（当前配置没有改动）：{ex.Message}"],
                    Revision = ConfigFileRevision.Compute(Path.GetFullPath(path)),
                };
            }

            var oldConfig = this.currentConfig;

            try
            {
                await this.SaveConfigAsync(new AppCrawlerConfig()).ConfigureAwait(false);
            }            catch (Exception ex)
            {
                return new ConfigReloadResult
                {
                    Success = false,
                    KeptPreviousConfig = true,
                    Errors = [$"恢复默认写入失败：{ex.Message}"],
                    Revision = ConfigFileRevision.Compute(Path.GetFullPath(path)),
                    BackupPath = backupPath,
                };
            }

            this.lastResetBackupPath = backupPath;

            // SaveConfigAsync 已经把 currentConfig 换成默认值，这里比较的是"恢复前 vs 恢复后"
            var changedSections = BuildChangedSections(oldConfig, this.currentConfig);

            return new ConfigReloadResult
            {
                Success = true,
                Revision = ConfigFileRevision.Compute(Path.GetFullPath(path)),
                BackupPath = backupPath,

                // 一并给出"哪些节被清掉了"：页面上没必要再自己算一遍
                ChangedSections = changedSections,
            };
        }

        /// <summary>
        /// 撤回上一次"恢复默认"：把当时的备份原样写回去并重新加载.
        /// </summary>
        /// <returns>撤回结果.</returns>
        /// <remarks>
        /// 只认服务端自己记下的那份备份（<see cref="LastResetBackupPath"/>），不接受调用方传路径：
        /// 一个能"把任意路径拷成配置文件"的接口等于让本机任意文件都能被当成配置读进来。
        /// 撤回成功后把这个记录清空——备份还留在磁盘上，但同一个按钮不该能点第二次却没有新备份。
        /// </remarks>
        public async Task<ConfigReloadResult> RestoreFromResetBackupAsync()
        {
            var backupPath = this.lastResetBackupPath;

            if (string.IsNullOrEmpty(backupPath))
            {
                return new ConfigReloadResult
                {
                    Success = false,
                    KeptPreviousConfig = true,
                    Errors = ["没有可撤回的恢复默认：本进程还没执行过恢复默认，或上一次撤回已经完成"],
                    Revision = ConfigFileRevision.Compute(Path.GetFullPath(this.defaultConfigPath)),
                };
            }

            if (!File.Exists(backupPath))
            {
                return new ConfigReloadResult
                {
                    Success = false,
                    KeptPreviousConfig = true,
                    Errors = [$"备份文件已不存在，无法撤回：{Path.GetFileName(backupPath)}"],
                    Revision = ConfigFileRevision.Compute(Path.GetFullPath(this.defaultConfigPath)),
                };
            }

            try
            {
                File.Copy(backupPath, this.defaultConfigPath, overwrite: true);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "撤回恢复默认时写入失败");

                return new ConfigReloadResult
                {
                    Success = false,
                    KeptPreviousConfig = true,
                    Errors = [$"撤回失败，写入配置时出错：{ex.Message}"],
                    Revision = ConfigFileRevision.Compute(Path.GetFullPath(this.defaultConfigPath)),
                    BackupPath = backupPath,
                };
            }

            var result = await this.TryReloadAsync().ConfigureAwait(false);

            if (result.Success)
            {
                this.lastResetBackupPath = null;
                this.logger.LogInformation("已用备份 {Backup} 撤回恢复默认", backupPath);
            }

            return result;
        }

        /// <summary>
        /// 生成"同目录 + 原名 + 标签 + 秒级时间戳"的备份路径，冲突时加序号.
        /// </summary>
        /// <remarks>
        /// 时间戳只精确到秒：同一秒内连点两次"恢复默认"会撞名。撞名时 <see cref="File.Copy(string, string, bool)"/>
        /// 传 <c>overwrite: false</c> 会直接抛，于是用户在第二次点的时候得到"备份失败、已中止"——
        /// 与其这样，不如加一个序号把两次备份都留下来。
        /// </remarks>
        private static string BuildBackupPath(string path, string tag)
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            var candidate = path + "." + tag + "-" + stamp;

            for (var i = 1; File.Exists(candidate) && i < 100; i++)
            {
                candidate = path + "." + tag + "-" + stamp + "-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return candidate;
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

                var brokenBackupPath = await this.WriteConfigFileAsync(path, configToSave).ConfigureAwait(false);
                this.lastBrokenBackupPath = brokenBackupPath;

                // 写成功了：之前"文件读不出来"的状态随之解除
                this.lastReloadError = null;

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
            finally
            {
                // 写成功：文件现在就是这份配置，记下版本，别让自己下一次保存被自己判成冲突。
                // 写失败：记的是磁盘上真实的那一份，下一次 SyncWithDiskAsync 会照实重载
                this.lastFileRevision = ConfigFileRevision.Compute(Path.GetFullPath(path));
            }
        }

        /// <summary>
        /// 与磁盘对齐：文件被别的入口改过就重新加载，返回对齐后的版本号.
        /// </summary>
        /// <returns>对齐之后磁盘上那份配置的版本号.</returns>
        /// <remarks>
        /// <para>这是"双入口同时开着"这个场景的补丁。此前三个源对不上：配置页 <c>GET /api/config</c>
        /// 读进程内存、解析器读 <c>IConfiguration</c>（跟着文件走）、保存又是拿内存里的整份去覆盖文件。
        /// 于是 A 存完 <c>author</c> 后，B 的界面还显示旧的，B 一保存就把 <c>author</c> 抹掉了。</para>
        /// <para>现在 GET 前先过一次 <c>SyncWithDiskAsync</c>：界面永远跟着文件；文件被改过就先重载，
        /// 再让调用方拿版本号去和提交值比对，对不上就拒绝这次保存（而不是静默覆盖）。</para>
        /// <para>重载会触发 <see cref="ConfigChanged"/>：别的入口改的配置对解析器也要立刻生效，
        /// 不能让"界面看到了新值、抓取还用着旧值"。</para>
        /// <para>重载用的是 <see cref="TryReloadAsync"/> 而不是 <see cref="LoadConfigAsync"/>：文件被手改坏时
        /// 必须保留当前配置，不能把用户配好的东西换成默认值。</para>
        /// </remarks>
        public async Task<string> SyncWithDiskAsync()
        {
            var path = Path.GetFullPath(this.defaultConfigPath);
            var current = ConfigFileRevision.Compute(path);

            if (string.Equals(current, this.lastFileRevision, StringComparison.Ordinal))
            {
                return current;
            }

            this.logger.LogInformation(
                "配置在磁盘上被改动，尝试重新加载（版本 {Revision}）：可能是另一个入口保存的，也可能是手改的文件",
                current);

            var result = await this.TryReloadAsync().ConfigureAwait(false);

            // 失败时也返回文件现状：页面拿着这个版本号去保存会得到 409，
            // 这样"文件是坏的"这件事不会被悄悄绕过（而不是让页面用旧配置把它覆盖掉）
            return result.Revision;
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
        /// Gets 上一次重载失败的原因；没有失败时为 null.
        /// </summary>
        /// <remarks>
        /// 文件被手改坏之后内存里保留的是上一份好配置，界面上却看不出异常；
        /// 这个值让配置页能显示"文件当前是坏的，页面显示的是上次成功加载的那一份"。
        /// </remarks>
        public string? LastReloadError => this.lastReloadError;

        /// <summary>
        /// Gets 上一次保存时因原文件不是合法 JSON 而做的备份路径；没有备份则为 null.
        /// </summary>
        public string? LastBrokenBackupPath => this.lastBrokenBackupPath;

        /// <summary>
        /// Gets 上一次"恢复默认"留下的备份路径；撤回成功后为 null.
        /// </summary>
        public string? LastResetBackupPath => this.lastResetBackupPath;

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

                    // 用 TryReloadAsync 而不是 LoadConfigAsync：手改文件写错时保留当前配置，
                    // 否则一次"少写一个逗号"就会把用户配好的规则全换成默认值
                    await this.TryReloadAsync();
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
        /// <returns>原文件不是合法 JSON 时的备份路径；没有备份则为 null.</returns>
        /// <remarks>
        /// <para>不能整份覆盖：appsettings.json 里还有 <c>Monitor</c>（<c>ApiToken</c>，写接口的令牌）和
        /// <c>Logging:File</c>（滚动日志），它们不在 <see cref="AppCrawlerConfig"/> 里。以前这里
        /// <c>Serialize(new { CrawlerConfig, Logging, AllowedHosts })</c> 直接覆盖整份文件，
        /// 一次"保存配置"就把 API 令牌和文件日志配置抹掉了——令牌没了等于鉴权静默关闭。</para>
        /// <para><c>Logging</c> 只建模了 <c>LogLevel</c>，所以按对象递归合并，<c>File</c> 段跟着留下。</para>
        /// <para>先写 <c>.tmp</c> 再改名：中途失败不会留下半份 appsettings（那会被下一次启动当成"文件坏了"退回默认）。</para>
        /// <para>根不是对象的旧文件（例如被改成了数组）仍然拒绝写：覆盖一份看不懂结构的配置等于替用户删东西。</para>
        /// <para>但"根本不是合法 JSON"要区别对待：那通常是用户手改写错了，而他此刻很可能正想用页面把配置救回来。
        /// 硬拒会把人锁死——文件坏着不能重载、也不能保存。所以先把原文件原样备份成
        /// <c>appsettings.json.broken-时间戳</c>，再按当前配置整份写入，并把备份路径返回给调用方。</para>
        /// </remarks>
        private async Task<string?> WriteConfigFileAsync(string path, AppCrawlerConfig config)
        {
            var root = new JsonObject();
            string? brokenBackupPath = null;

            if (File.Exists(path))
            {
                var existingText = await File.ReadAllTextAsync(path);
                if (!string.IsNullOrWhiteSpace(existingText))
                {
                    try
                    {
                        root = JsonNode.Parse(existingText) as JsonObject
                            ?? throw new InvalidOperationException($"配置文件 {path} 的根不是 JSON 对象，拒绝覆盖");
                    }
                    catch (JsonException ex)
                    {
                        brokenBackupPath = path + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss");

                        // 备份失败就不写：宁可让用户继续看到错误，也不能把原文丢掉
                        File.Copy(path, brokenBackupPath, overwrite: true);
                        this.logger.LogWarning(
                            ex,
                            "现有配置文件不是合法 JSON，已原样备份到 {Backup}，本次按当前配置整份写入",
                            brokenBackupPath);

                        root = new JsonObject();
                    }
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

            return brokenBackupPath;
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