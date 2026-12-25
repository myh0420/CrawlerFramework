// <copyright file="ConfigController.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Controllers
{
    using System.Diagnostics;
    using CrawlerFramework.CrawlerCore.Configuration;
    using CrawlerFramework.CrawlerCore.Diagnostics;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration;
    using CrawlerFramework.CrawlerMonitor.Filters;
    using CrawlerFramework.CrawlerMonitor.Models;
    using Microsoft.AspNetCore.Mvc;

    // [ApiController]
    // [Route("api/[controller]")]

    /// <summary>
    /// 配置控制器.
    /// </summary>
    public class ConfigController : Controller
    {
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
        [HttpGet]
        [Route("/api/config")]
        public IActionResult GetConfig()
        {
            var config = this.configService.GetCurrentConfig();
            return this.Ok(config);
        }

        /// <summary>
        /// 更新配置.
        /// </summary>
        /// <param name="config">要更新的配置.</param>
        /// <returns>更新结果.</returns>
        [HttpPost]
        [Route("/api/config")]
        [LoopbackOnly]
        public async Task<IActionResult> UpdateConfig([FromBody] AppCrawlerConfig config)
        {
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
                return this.Ok(new
                {
                    success = true,
                    message = "Configuration updated successfully",
                    normalizedSections,
                });
            }
            catch (Exception ex)
            {
                return this.StatusCode(500, new { success = false, error = SafeErrorText.Sanitize(ex.Message) });
            }
        }

        /// <summary>
        /// 重置配置.
        /// </summary>
        /// <returns>重置结果.</returns>
        [HttpPost("reset")]
        [Route("/api/config/reset")]
        [LoopbackOnly]
        public async Task<IActionResult> ResetConfig()
        {
            try
            {
                var defaultConfig = new AppCrawlerConfig();
                await this.configService.SaveConfigAsync(defaultConfig);
                return this.Ok(new { success = true, message = "Configuration reset to defaults" });
            }
            catch (Exception ex)
            {
                return this.StatusCode(500, new { success = false, error = SafeErrorText.Sanitize(ex.Message) });
            }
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

            return this.Ok(new
            {
                isValid = result.IsValid,
                errors = result.Errors,
                warnings = result.Warnings,
                source = isDraft ? "draft" : "current",
            });
        }

        /// <summary>
        /// 重新加载配置.
        /// </summary>
        /// <returns>重新加载结果.</returns>
        [HttpPost("reload")]

        [Route("/api/config/reload")]
        [LoopbackOnly]
        public async Task<IActionResult> ReloadConfig()
        {
            try
            {
                await this.configService.LoadConfigAsync();
                return this.Ok(new { success = true, message = "Configuration reloaded from file" });
            }
            catch (Exception ex)
            {
                return this.StatusCode(500, new { success = false, error = SafeErrorText.Sanitize(ex.Message) });
            }
        }
    }
}