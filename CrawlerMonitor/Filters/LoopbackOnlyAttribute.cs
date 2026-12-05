// <copyright file="LoopbackOnlyAttribute.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Filters;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

/// <summary>
/// 写操作保护：默认只允许本机回环调用；配置了 API Token 后，远端带正确 Token 也放行.
/// </summary>
/// <remarks>
/// 监控站没有账号体系，写操作（启停爬虫、加种子、删数据、改配置）必须挡住外部来源。
/// 只做回环校验时，部署到服务器/容器就只能靠前置反向代理；加上可选 Token 后可以直连部署。
/// Token 通过 <c>Monitor:ApiToken</c> 配置或环境变量 <c>CRAWLER_MONITOR_TOKEN</c> 提供，留空即退回“仅回环”。
/// </remarks>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class LoopbackOnlyAttribute : ActionFilterAttribute
{
    /// <summary>
    /// 携带 Token 的请求头.
    /// </summary>
    public const string TokenHeaderName = "X-Api-Token";

    /// <summary>
    /// Token 配置键.
    /// </summary>
    public const string TokenConfigurationKey = "Monitor:ApiToken";

    /// <summary>
    /// Token 环境变量（优先级高于配置文件，避免把密钥写进仓库）.
    /// </summary>
    public const string TokenEnvironmentVariable = "CRAWLER_MONITOR_TOKEN";

    /// <summary>
    /// 在动作执行前校验来源地址或 Token.
    /// </summary>
    /// <param name="context">动作执行上下文.</param>
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var httpContext = context.HttpContext;
        var remote = httpContext.Connection.RemoteIpAddress;

        if (remote != null && IPAddress.IsLoopback(remote))
        {
            base.OnActionExecuting(context);
            return;
        }

        var expectedToken = ResolveToken(httpContext.RequestServices);

        if (!string.IsNullOrEmpty(expectedToken) && IsTokenValid(httpContext.Request, expectedToken))
        {
            base.OnActionExecuting(context);
            return;
        }

        context.Result = new ObjectResult(new
        {
            error = "Forbidden",
            message = string.IsNullOrEmpty(expectedToken)
                ? "该操作仅允许在本机调用；如需远程管理，请配置 Monitor:ApiToken（或环境变量 CRAWLER_MONITOR_TOKEN），并携带 X-Api-Token 请求头。"
                : "该操作需要有效的 API Token（请求头 X-Api-Token，或 Authorization: Bearer <token>）。",
            remote = remote?.ToString() ?? "unknown",
        })
        {
            StatusCode = StatusCodes.Status403Forbidden,
        };
    }

    /// <summary>
    /// 读取期望的 Token：环境变量优先，其次配置文件.
    /// </summary>
    /// <param name="services">请求服务容器.</param>
    /// <returns>Token，未配置时返回 null.</returns>
    private static string? ResolveToken(IServiceProvider services)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(TokenEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment.Trim();
        }

        var fromConfiguration = services.GetService<IConfiguration>()?[TokenConfigurationKey];
        return string.IsNullOrWhiteSpace(fromConfiguration) ? null : fromConfiguration.Trim();
    }

    /// <summary>
    /// 校验请求携带的 Token，使用定时比较避免按字节耗时泄露前缀.
    /// </summary>
    /// <param name="request">HTTP 请求.</param>
    /// <param name="expected">期望 Token.</param>
    /// <returns>是否匹配.</returns>
    private static bool IsTokenValid(HttpRequest request, string expected)
    {
        var provided = request.Headers[TokenHeaderName].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(provided))
        {
            var authorization = request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authorization) &&
                authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                provided = authorization["Bearer ".Length..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(provided))
        {
            return false;
        }

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);

        return providedBytes.Length == expectedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}