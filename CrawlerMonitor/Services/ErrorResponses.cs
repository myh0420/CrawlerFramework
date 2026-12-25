namespace CrawlerFramework.CrawlerMonitor.Services;

using System.Diagnostics;
using CrawlerFramework.CrawlerCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

/// <summary>
/// 统一的错误响应：分级文案 + traceId，状态码跟着分级走（<c>User</c> → 400，<c>Log</c> → 500）.
/// </summary>
/// <remarks>
/// <para>
/// 以前每个 catch 都是两行：<c>LogError(ex, "Failed to ...")</c> + <c>StatusCode(500, new { error = ex.Message })</c>。
/// 这样有三个问题：消息分级没有（I/O 的内部细节也直接回）、响应里没有追踪 id（用户说"报错了"时无从上日志里找）、
/// 二十多处各写一遍容易走样。第 75 项全部收敛到这里。
/// </para>
/// <para>
/// 第 76 项让状态码跟随分级，但入口名还叫 <c>ServerError</c> 且并存一个 <c>BadRequest</c> 别名 ——
/// 名字与行为不符（"ServerError" 会回 400，两个名字做同一件事，后来者不知道该用哪个）。
/// 第 77 项合并成单一入口 <c>Fail</c>：做什么由异常类型决定，调用点不需要先判断该用 400 还是 500。
/// </para>
/// <para>
/// 503（存储暂时不可用）不在这里：那是"服务还活着、数据源暂时读不到"，形态与 4xx/5xx 错误不同（要带 <c>Retry-After</c>），
/// 见 <see cref="StorageGateResponse"/>。
/// </para>
/// </remarks>
internal static class ErrorResponses
{
    /// <summary>
    /// 记日志并返回错误响应：<c>User</c> → 400，<c>Log</c> → 500.
    /// </summary>
    /// <param name="controller">当前控制器（用于取 HttpContext 与写响应）.</param>
    /// <param name="logger">日志；为 null 时只返回响应（部分控制器本来就没有 logger）.</param>
    /// <param name="exception">异常.</param>
    /// <param name="operation">操作名，用于日志与响应；为空时用请求路径.</param>
    /// <param name="includeSuccess">是否带上 <c>success=false</c>（Config/Export 两个控制器的既有契约）.</param>
    /// <returns>400（<c>User</c>）或 500（<c>Log</c>）响应.</returns>
    public static IActionResult Fail(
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
    /// 没有 logger 的控制器用的重载.
    /// </summary>
    /// <param name="controller">当前控制器.</param>
    /// <param name="exception">异常.</param>
    /// <param name="operation">操作名；为空时用请求路径.</param>
    /// <param name="includeSuccess">是否带上 <c>success=false</c>.</param>
    /// <returns>400（<c>User</c>）或 500（<c>Log</c>）响应.</returns>
    public static IActionResult Fail(
        ControllerBase controller,
        Exception exception,
        string? operation = null,
        bool includeSuccess = false)
        => Fail(controller, null, exception, operation, includeSuccess);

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
