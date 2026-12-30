// <copyright file="ConfigController.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Controllers
{
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using CrawlerFramework.CrawlerCore.Configuration;
    using CrawlerFramework.CrawlerCore.Diagnostics;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;
    using CrawlerFramework.CrawlerMonitor.Filters;
    using CrawlerFramework.CrawlerMonitor.Models;
    using CrawlerFramework.CrawlerMonitor.Services;
    using Microsoft.AspNetCore.Mvc;

    // [ApiController]
    // [Route("api/[controller]")]

    /// <summary>
    /// 配置控制器.
    /// </summary>
    public class ConfigController : Controller
    {
        /// <summary>
        /// 配置版本号的请求/响应头名.
        /// </summary>
        /// <remarks>
        /// GET 用它回传"这份配置是哪一版"，POST 用它带回"我改的是哪一版"。
        /// 用头而不是 body 字段：body 必须保持"就是配置本身"，否则前端拿到的原文不能原样当底板回传。
        /// </remarks>
        private const string ConfigRevisionHeader = "X-Config-Revision";

        /// <summary>
        /// 配置服务.
        /// </summary>
        private readonly IConfigService configService;

        /// <summary>
        /// 配置验证器.
        /// </summary>
        private readonly IConfigValidator configValidator;

        /// <summary>
        /// 初始化 <see cref="ConfigController"/> 类的新实例.
        /// </summary>
        /// <param name="configService">配置服务.</param>
        /// <param name="configValidator">配置验证器.</param>
        public ConfigController(IConfigService configService, IConfigValidator configValidator)
        {
            this.configService = configService ?? throw new ArgumentNullException(nameof(configService), "配置服务参数不能为空");
            this.configValidator = configValidator ?? throw new ArgumentNullException(nameof(configValidator), "配置验证器参数不能为空");
        }

        // [HttpGet]
        // [Route("config")]
        // [Route("Config/Index")]

        /// <summary>
        /// 显示当前配置.
        /// </summary>
        /// <returns>当前配置视图.</returns>
        public IActionResult Index()
        {
            var config = this.configService.GetCurrentConfig();
            return this.View(config);
        }

        // [HttpGet]
        // [Route("config/edit")]
        // public IActionResult Edit()
        // {
        //    var config = _configService.GetCurrentConfig();
        //    return View(config);
        // }

        /// <summary>
        /// 获取当前配置.
        /// </summary>
        /// <returns>当前配置.</returns>
        /// <remarks>
        /// <para>先与磁盘对齐再返回：两个入口（桌面壳 + 网页）各跑一个进程，A 保存后 B 的界面如果还显示旧值，
        /// B 一改一存就会把 A 的改动整份抹掉。对齐之后界面永远等于文件里的那一份。</para>
        /// <para>版本号走响应头 <c>X-Config-Revision</c> 而不是塞进 body：body 就是配置本体，
        /// 加个字段会让"body 能否直接反序列化成 AppCrawlerConfig"这条约定失效（页面还把 body 原样当底板）。</para>
        /// </remarks>
        [HttpGet]
        [Route("/api/config")]
        public async Task<IActionResult> GetConfig()
        {
            var revision = await this.configService.SyncWithDiskAsync().ConfigureAwait(false);
            var config = this.configService.GetCurrentConfig();

            this.Response.Headers[ConfigRevisionHeader] = revision;

            // 文件当前读不出来（手改写错了）时只回一个标记：错误正文可能带中文与路径，
            // 塞进 HTTP 头既不合规也不好读；具体原因由 /api/config/reload 的 400 正文给出
            if (!string.IsNullOrEmpty(this.configService.LastReloadError))
            {
                this.Response.Headers["X-Config-Load-Error"] = "1";
            }

            return this.Ok(config);
        }

        /// <summary>
        /// 更新配置.
        /// </summary>
        /// <returns>更新结果.</returns>
        /// <remarks>
        /// <para>
        /// 不用 <c>[FromBody]</c>：框架会把请求流一次性读走，之后就没法回答
        /// "这次请求到底有没有带 Parsing 节"。而这个问题很要紧 —— 配置页只发七节，
        /// 若按默认值写回，用户手配的字段抽取规则（CSS/XPath）会被一次"保存"清空。
        /// 所以先读原文，body 里没有 parsing 键就把当前值补进去。
        /// </para>
        /// <para>
        /// 合并口径与 <c>WriteConfigFileAsync</c> 一致：只覆盖我们建模的键，文件里其它段原样保留。
        /// </para>
        /// </remarks>
        [HttpPost]
        [Route("/api/config")]
        [LoopbackOnly]
        public async Task<IActionResult> UpdateConfig()
        {
            var bodyText = await this.ReadRequestBodyAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(bodyText))
            {
                return this.BadRequest(new
                {
                    success = false,
                    errors = new[] { "Request body is required" },
                });
            }

            JsonObject root;
            try
            {
                root = JsonNode.Parse(bodyText) as JsonObject
                    ?? throw new JsonException("请求体必须是 JSON 对象");
            }
            catch (JsonException ex)
            {
                return this.BadRequest(new
                {
                    success = false,
                    errors = new[] { $"请求体不是合法的 JSON 对象：{ex.Message}" },
                });
            }

            // 并发保存保护。页面每次 GET 都会拿到当时的版本号，保存时原样带回来；
            // 如果文件已经不是那一版（另一个入口存过，或有人手改了文件），这次提交的整份配置
            // 是基于旧快照的——直接写就是把别人的改动静默抹掉。宁可拒掉让人刷新，也不要"存成功了但丢了东西"。
            // 注意顺序：SyncWithDiskAsync 会先重载，所以下面 PinParsingSection 补的是最新值，
            // 现在的内存值而不是打开页面那一刻的值。
            var currentRevision = await this.configService.SyncWithDiskAsync().ConfigureAwait(false);
            var submittedRevision = this.Request.Headers[ConfigRevisionHeader].ToString();
            if (!string.IsNullOrEmpty(submittedRevision)
                && !string.Equals(submittedRevision, currentRevision, StringComparison.Ordinal))
            {
                return this.Conflict(new
                {
                    success = false,
                    conflict = true,
                    errors = new[]
                    {
                        $"配置已被另一个入口修改：你打开页面时是 {submittedRevision}，磁盘上现在是 {currentRevision}。",
                        "本次没有写入任何内容。请点「重新读取」或刷新页面后再改一次——"
                        + "现在直接保存会用旧值覆盖对方刚存的东西。",
                    },
                    submittedRevision,
                    currentRevision,
                });
            }

            var parsingPinned = ParsingSectionGuard.PinParsingSection(root, this.configService.GetCurrentConfig());
            AppCrawlerConfig? config;
            try
            {
                config = ParsingSectionGuard.DeserializeConfig(root);
            }
            catch (JsonException ex)
            {
                return this.BadRequest(new
                {
                    success = false,
                    errors = new[] { $"配置字段类型不对：{ex.Message}" },
                });
            }

            if (config == null)
            {
                return this.BadRequest(new
                {
                    success = false,
                    errors = new[] { "Request body is required" },
                });
            }

            // 显式 null 的配置节按"未配置 = 默认值"补齐（口径同 15.37 / 15.38）。
            // 补完再校验，校验器和保存路径看到的都是完整的对象，下游不会拿到 null 节。
            var normalizedSections = ConfigSectionNormalizer.FillMissingSections(config);

            // 验证配置
            var validationResult = this.configValidator.Validate(config);
            if (!validationResult.IsValid)
            {
                return this.BadRequest(new
                {
                    success = false,
                    errors = validationResult.Errors,
                    warnings = validationResult.Warnings,
                });
            }

            // 字段规则单独验：CSS 写错（:has / :nth-of-type(an+b) 这类不支持）必须当场拒掉。
            // 存进去再等抓取时才发现，表现是"这页字段永远是空的"，比 400 难查一个数量级
            var ruleErrors = ParsingRuleValidator.Validate(config.CrawlerConfig.Parsing.SelectorExtraction);
            if (ruleErrors.Count > 0)
            {
                return this.BadRequest(new
                {
                    success = false,
                    errors = ruleErrors,
                    warnings = validationResult.Warnings,
                });
            }

            // ConfigCenter 决定"配置从哪里读"，只在启动时由 ConfigServiceFactory 选定，写不进去也不会热更新。
            // 静默忽略比报错更糟：接口回 success，用户以为改了。这里明确拒绝并点名差异。
            var configCenterChanges = ConfigCenterChangeDetector.DescribeChanges(
                this.configService.GetCurrentConfig().ConfigCenter,
                config.ConfigCenter);
            if (configCenterChanges.Count > 0)
            {
                return this.BadRequest(new
                {
                    success = false,
                    errors = new[]
                    {
                        "ConfigCenter cannot be changed through this endpoint: it is read once at startup "
                        + "(it decides where configuration comes from) and is never hot-reloaded. "
                        + "Edit appsettings.json and restart the process instead.",
                    },
                    configCenterChanges,
                });
            }

            try
            {
                await this.configService.SaveConfigAsync(config);

                // 回传新版本号：页面下一次保存要带着它，否则会被自己刚写的那一版判成冲突。
                // SaveConfigAsync 写完已经把"我见到的版本"更新成文件现状，所以这里不会白重载一次
                this.Response.Headers[ConfigRevisionHeader] =
                    await this.configService.SyncWithDiskAsync().ConfigureAwait(false);

                return this.Ok(new
                {
                    success = true,
                    message = "配置已更新",
                    normalizedSections,

                    // 这次请求没带 Parsing，字段规则用的是当前配置里的那一份：
                    // 不说明白，用户下次看到"我明明发了完整配置"会以为是脏数据
                    parsingPinned,

                    // 原文件不是合法 JSON（手改写错了）时保存会把原文备份一份再整份写入：
                    // 不告诉用户备份去了哪里，他会以为自己的手改被程序悄悄吃掉了
                    brokenConfigBackupedTo = this.configService.LastBrokenBackupPath,
                });
            }
            catch (Exception ex)
            {
                return ErrorResponses.Fail(this, ex, includeSuccess: true);
            }
        }

        /// <summary>
        /// 重置配置.
        /// </summary>
        /// <returns>重置结果.</returns>
        /// <remarks>
        /// 恢复默认前会先把现有文件原样备份，并把备份路径回给页面：这一次点击会抹掉字段抽取规则、
        /// 域名白名单、代理列表和种子网址，而这些控件都在别的标签页上——用户在「基础」页点它时看不见。
        /// 备份失败时不执行恢复（见 <c>JsonConfigService.ResetToDefaultAsync</c>）。
        /// </remarks>
        [HttpPost("reset")]
        [Route("/api/config/reset")]
        [LoopbackOnly]
        public async Task<IActionResult> ResetConfig()
        {
            var result = await this.configService.ResetToDefaultAsync().ConfigureAwait(false);

            if (!result.Success)
            {
                return this.BadRequest(new
                {
                    success = false,
                    keptPreviousConfig = result.KeptPreviousConfig,
                    errors = result.Errors,
                    resetBackupPath = result.BackupPath,
                    revision = result.Revision,
                    message = result.Errors.Count > 0 ? result.Errors[0] : "恢复默认失败",
                });
            }

            this.Response.Headers[ConfigRevisionHeader] = result.Revision;

            return this.Ok(new
            {
                success = true,
                message = "已恢复默认配置",
                resetBackupPath = result.BackupPath,
                revision = result.Revision,
                changedSections = result.ChangedSections,
            });
        }

        /// <summary>
        /// 撤回上一次"恢复默认"，把当时留下的备份还原回去.
        /// </summary>
        /// <returns>撤回结果.</returns>
        /// <remarks>
        /// 用 <c>LastResetBackupPath</c> 记下的那份备份，不接收调用方传路径——
        /// 否则这个接口就成了"把本机任意文件拷成配置文件"。
        /// </remarks>
        [HttpPost("restore-reset")]
        [Route("/api/config/restore-reset")]
        [LoopbackOnly]
        public async Task<IActionResult> RestoreFromResetBackup()
        {
            var backupPath = this.configService.LastResetBackupPath;
            var result = await this.configService.RestoreFromResetBackupAsync().ConfigureAwait(false);

            if (!result.Success)
            {
                return this.BadRequest(new
                {
                    success = false,
                    keptPreviousConfig = result.KeptPreviousConfig,
                    errors = result.Errors,
                    revision = result.Revision,
                    message = result.Errors.Count > 0 ? result.Errors[0] : "撤回失败",
                });
            }

            this.Response.Headers[ConfigRevisionHeader] = result.Revision;

            return this.Ok(new
            {
                success = true,
                message = "已撤回，配置还原到恢复默认之前",
                restoredFrom = string.IsNullOrEmpty(backupPath) ? null : Path.GetFileName(backupPath),
                revision = result.Revision,
                changedSections = result.ChangedSections,
            });
        }

        /// <summary>
        /// 验证配置：带 <c>draft</c> 时验证请求体里的草稿（表单还没保存也能验），否则验证当前生效配置.
        /// 之前无参实现只能验"已保存的配置"，页面却把整份表单 POST 上来，用户改了表单点验证得到的
        /// 仍是旧配置的结论；用 <c>draft</c> 包一层既不改变老调用方（空体仍是验当前配置），又能验草稿。
        /// </summary>
        /// <param name="request">可选的草稿验证请求.</param>
        /// <returns>验证结果.</returns>
        [HttpPost("validate")]

        [Route("/api/config/validate")]
        public IActionResult ValidateCurrentConfig([FromBody] DraftValidationRequest? request = null)
        {
            var isDraft = request?.Draft != null;
            var config = request?.Draft ?? this.configService.GetCurrentConfig();

            if (isDraft)
            {
                // 草稿同样要补齐显式 null 节，否则校验器看到 null 节会报和真实保存不一致的错
                ConfigSectionNormalizer.FillMissingSections(config);
            }

            var result = this.configValidator.Validate(config);

            // 字段规则的错误合成一条第 11 类，否则"校验通过"点完却发现保存被拒，用户会以为是两套标准
            var ruleErrors = ParsingRuleValidator.Validate(config.CrawlerConfig?.Parsing?.SelectorExtraction);
            var errors = result.Errors.Concat(ruleErrors).ToList();

            return this.Ok(new
            {
                isValid = result.IsValid && ruleErrors.Count == 0,
                errors,
                warnings = result.Warnings,
                source = isDraft ? "draft" : "current",
            });
        }

        /// <summary>
        /// 重新加载配置.
        /// </summary>
        /// <returns>重新加载结果.</returns>
        /// <remarks>
        /// <para>用 <c>TryReloadAsync</c> 而不是 <c>LoadConfigAsync</c>：后者读不出来会退回默认配置，
        /// 于是"手改文件少一个逗号 → 点重载 → 规则全没了 → 接口回 200 已重新载入"，
        /// 用户拿到的是"成功"和一份被清空的配置。</para>
        /// <para>现在读失败回 400 并点名原因，内存里的配置保持不动——否则下一次保存会把默认值写回文件。</para>
        /// </remarks>
        [HttpPost("reload")]

        [Route("/api/config/reload")]
        [LoopbackOnly]
        public async Task<IActionResult> ReloadConfig()
        {
            try
            {
                var result = await this.configService.TryReloadAsync().ConfigureAwait(false);

                this.Response.Headers[ConfigRevisionHeader] = result.Revision;

                if (!result.Success)
                {
                    return this.BadRequest(new
                    {
                        success = false,
                        keptPreviousConfig = result.KeptPreviousConfig,
                        errors = result.Errors,
                        warnings = result.Warnings,
                        revision = result.Revision,
                        message = result.KeptPreviousConfig
                            ? "配置文件当前读不出来，已保留上一份可用配置。修好文件后再点一次重载。"
                            : "重新加载失败",
                    });
                }

                return this.Ok(new
                {
                    success = true,
                    message = "已从配置文件重新载入",
                    warnings = result.Warnings,
                    revision = result.Revision,
                    changedSections = result.ChangedSections,
                });
            }
            catch (Exception ex)
            {
                return ErrorResponses.Fail(this, ex, includeSuccess: true);
            }
        }

        /// <summary>
        /// 把请求体读成字符串，并把流位置绕回开头（供后续再读）.
        /// </summary>
        /// <returns>请求体原文；读不到时为空串.</returns>
        private async Task<string> ReadRequestBodyAsync()
        {
            this.Request.EnableBuffering();
            using var reader = new StreamReader(
                this.Request.Body,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 1024,
                leaveOpen: true);
            var text = await reader.ReadToEndAsync().ConfigureAwait(false);
            this.Request.Body.Position = 0;
            return text;
        }
    }
}