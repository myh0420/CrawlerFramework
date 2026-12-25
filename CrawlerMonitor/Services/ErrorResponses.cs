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
    /// 记日志并返回 500 响应体.
    /// </summary>
    /// <param name="controller">当前控制器（用于取 HttpContext 与写响应）.</param>
    /// <param name="logger">日志；为 null 时只返回响应（部分控制器本来就没有 logger）.</param>
    /// <param name="exception">异常.</param>
    /// <param name="operation">操作名，用于日志与响应；为空时用请求路径.</param>
    /// <param name="includeSuccess">是否带上 <c>success=false</c>（Config/Export 两个控制器的既有契约）.</param>
    /// <returns>500 响应.</returns>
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

        // 日志里也带 traceId：用户在面板上看到 traceId，就能在日志里搜到同一条
        logger?.LogError(
            exception,
            "{Operation} failed (traceId: {TraceId}, exposure: {Exposure})",
            operation,
            traceId,
            level);

        object body = includeSuccess
            ? new { success = false, error = text, level = level.ToString().ToLowerInvariant(), traceId }
            : new { error = text, level = level.ToString().ToLowerInvariant(), traceId };

        return controller.StatusCode(StatusCodes.Status500InternalServerError, body);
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
