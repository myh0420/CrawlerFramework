namespace CrawlerFramework.CrawlerMonitor.Services;

using System.Diagnostics;
using CrawlerFramework.CrawlerCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

/// <summary>
/// 统一的 500 响应：分级文案 + traceId，并把 traceId 一起写进日志，让响应与日志能对上.
/// </summary>
/// <remarks>
/// <para>
/// 以前每个 catch 都是两行：<c>LogError(ex, "Failed to ...")</c> + <c>StatusCode(500, new { error = ex.Message })</c>。
/// 这样有三个问题：消息分级没有（I/O 的内部细节也直接回）、响应里没有追踪 id（用户说"报错了"时无从上日志里找）、
/// 二十多处各写一遍容易走样。全部收敛到这里。
/// </para>
/// <para>
/// traceId 取 <see cref="Activity.Current"/> 的 W3C TraceId（与 OpenTelemetry / ASP.NET 请求日志同一口径），
/// 没有 Activity 时退回 <see cref="HttpContext.TraceIdentifier"/>。
/// </para>
/// </remarks>
internal static class ErrorResponses
{
    /// <summary>
    /// 记日志并返回错误响应：状态码跟着分级走（<c>User</c> → 400，<c>Log</c> → 500）.
    /// </summary>
    /// <remarks>
    /// 第 75 项只加了 <c>level</c> 字段、状态码仍一律 500，结果会出现"<c>level:"user"</c> 却说服务端 500"的自相矛盾：
    /// 第 75 项实测 <c>GET /api/Monitor/urls/{url}</c> 传非法 URL 时就是 <c>500 + {"level":"user"}</c>。
    /// 本项让状态码与分级对齐：用户能自己改对的错是 4xx，服务端内部的错才是 5xx。
    /// </remarks>
    /// <param name="controller">当前控制器（用于取 HttpContext 与写响应）.</param>
    /// <param name="logger">日志；为 null 时只返回响应（部分控制器本来就没有 logger）.</param>
    /// <param name="exception">异常.</param>
    /// <param name="operation">操作名，用于日志与响应；为空时用请求路径.</param>
    /// <param name="includeSuccess">是否带上 <c>success=false</c>（Config/Export 两个控制器的既有契约）.</param>
    /// <returns>400（<c>User</c>）或 500（<c>Log</c>）响应.</returns>
    public static IActionResult ServerError(
        ControllerBase controller,
        ILogger? logger,
        Exception exception,
        string? operation = null,
        bool includeSuccess = false)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(exception);

        var http = controller.HttpContext;
        operation ??= http?.Request?.Path.Value ?? "request";

        var traceId = ResolveTraceId(http);
        var level = ErrorTextPolicy.Classify(exception);
        var text = ErrorTextPolicy.Describe(exception, traceId);
        var isUserFault = level == ErrorExposure.User;
        var statusCode = isUserFault
            ? StatusCodes.Status400BadRequest
            : StatusCodes.Status500InternalServerError;

        // 日志里也带 traceId：用户在面板上看到 traceId，就能在日志里搜到同一条
        if (isUserFault)
        {
            logger?.LogWarning(
                exception,
                "{Operation} rejected as bad request (traceId: {TraceId}, exposure: {Exposure})",
                operation,
                traceId,
                level);
        }
        else
        {
            logger?.LogError(
                exception,
                "{Operation} failed (traceId: {TraceId}, exposure: {Exposure})",
                operation,
                traceId,
                level);
        }

        object body = includeSuccess
            ? new { success = false, error = text, level = level.ToString().ToLowerInvariant(), traceId }
            : new { error = text, level = level.ToString().ToLowerInvariant(), traceId };

        return controller.StatusCode(statusCode, body);
    }

    /// <summary>
    /// 请求本身有错时的显式入口：语义同 <c>ServerError</c>（分级为 <c>User</c> 时给 400）.
    /// </summary>
    /// <remarks>
    /// 状态码已经跟着分级走了，这里保留一个名字更直白的入口，用于"我知道这是请求写错了"的调用点
    /// （种子 URL 校验、参数非法）；万一传进来 <c>Log</c> 级异常，仍然回 500 —— 400 会把服务端故障包装成调用方的错。
    /// </remarks>
    /// <param name="controller">当前控制器.</param>
    /// <param name="logger">日志；为 null 时只返回响应.</param>
    /// <param name="exception">异常.</param>
    /// <param name="operation">操作名；为空时用请求路径.</param>
    /// <param name="includeSuccess">是否带上 <c>success=false</c>.</param>
    /// <returns>400（<c>User</c>）或 500（<c>Log</c>）响应.</returns>
    public static IActionResult BadRequest(
        ControllerBase controller,
        ILogger? logger,
        Exception exception,
        string? operation = null,
        bool includeSuccess = false)
        => ServerError(controller, logger, exception, operation, includeSuccess);

    /// <summary>
    /// 存储读不动时的响应：503 + <c>Retry-After</c>，让调用方知道"不是坏了，是等会儿再来".
    /// </summary>
    /// <param name="controller">当前控制器.</param>
    /// <param name="logger">日志；为 null 时只返回响应.</param>
    /// <param name="exception">存储读异常.</param>
    /// <param name="operation">操作名；为空时用请求路径.</param>
    /// <returns>503 响应.</returns>
    public static IActionResult StorageUnavailable(
        ControllerBase controller,
        ILogger? logger,
        Exception exception,
        string? operation = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(exception);

        var http = controller.HttpContext;
        operation ??= http?.Request?.Path.Value ?? "request";
        var traceId = ResolveTraceId(http);

        logger?.LogWarning(
            exception,
            "{Operation} degraded: storage unreadable (traceId: {TraceId})",
            operation,
            traceId);

        // 头部与 body 都带重试间隔：头部给通用客户端，body 给面板（面板按 5s 轮询，读 body 更省事）
        controller.Response.Headers.RetryAfter = StorageReadFailure.RetryAfterSeconds.ToString();

        var body = new
        {
            error = StorageReadFailure.Note,
            level = "log",
            traceId,
            storageAvailable = false,
            storageState = "Unreadable",
            retryAfterSeconds = StorageReadFailure.RetryAfterSeconds,
        };

        return controller.StatusCode(StatusCodes.Status503ServiceUnavailable, body);
    }

    /// <summary>
    /// 没有 logger 的控制器用的重载.
    /// </summary>
    /// <param name="controller">当前控制器.</param>
    /// <param name="exception">异常.</param>
    /// <param name="operation">操作名；为空时用请求路径.</param>
    /// <param name="includeSuccess">是否带上 <c>success=false</c>.</param>
    /// <returns>500 响应.</returns>
    public static IActionResult ServerError(
        ControllerBase controller,
        Exception exception,
        string? operation = null,
        bool includeSuccess = false)
        => ServerError(controller, null, exception, operation, includeSuccess);

    /// <summary>
    /// 取本请求的追踪 id.
    /// </summary>
    /// <param name="context">HTTP 上下文（Defensive：允许为 null）.</param>
    /// <returns>追踪 id 字符串；取不到时为空串.</returns>
    public static string ResolveTraceId(HttpContext? context)
    {
        var activity = Activity.Current;
        if (activity != null)
        {
            return activity.TraceId.ToString();
        }

        return context?.TraceIdentifier ?? string.Empty;
    }
}
