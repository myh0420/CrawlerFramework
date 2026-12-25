// <copyright file="StorageGateResponse.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using System.Globalization;
using CrawlerFramework.CrawlerCore.Diagnostics;
using CrawlerFramework.CrawlerCore.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

/// <summary>
/// 把"存储暂时不可用"翻译成统一的 503 响应：初始化没完、以及初始化完了但读不动，两种情形共用一套正文.
/// </summary>
/// <remarks>
/// <para>
/// 存在的理由：读端点不止一个控制器（<c>MonitorController</c>、<c>ExportController</c>），
/// 如果各自拼 503 正文和 <c>Retry-After</c>，迟早会出现"同一个状态两种说法"。
/// 第 76 项之前确实有两种说法（初始化 / 读取失败字段各不相同），第 77 项起统一到
/// <see cref="StorageUnavailablePayload"/>：字段恒定，差别只在 <c>storageState</c>。
/// </para>
/// <para>
/// 这里只负责 HTTP 形态（状态码、<c>Retry-After</c> 头、日志），判定与正文都由可单测的纯逻辑产出。
/// </para>
/// </remarks>
public static class StorageGateResponse
{
    /// <summary>
    /// 存储未就绪时构造 503 响应；就绪时返回 null.
    /// </summary>
    /// <param name="controller">当前控制器（用于写响应头与构造结果）.</param>
    /// <param name="state">存储初始化状态；为 null 时视为已就绪.</param>
    /// <returns>503 结果，或 null 表示放行.</returns>
    public static IActionResult? Create(ControllerBase controller, StorageStartupState? state)
    {
        if (controller == null)
        {
            throw new ArgumentNullException(nameof(controller));
        }

        var decision = StorageReadinessGate.Evaluate(state);
        if (decision.Allow)
        {
            return null;
        }

        var payload = StorageUnavailablePayload.ForInitializing(
            decision.State,
            decision.InitSeconds,
            decision.RetryAfterSeconds,
            decision.Message ?? "存储尚未就绪，读端点暂不可用",
            ErrorResponses.ResolveTraceId(controller.HttpContext));

        return Write(controller, payload);
    }

    /// <summary>
    /// 存储读不动时构造 503 响应（初始化已完成，但这次读失败）.
    /// </summary>
    /// <param name="controller">当前控制器.</param>
    /// <param name="logger">日志；为 null 时只写响应.</param>
    /// <param name="exception">存储读异常.</param>
    /// <param name="operation">操作名；为空时用请求路径.</param>
    /// <returns>503 响应.</returns>
    public static IActionResult FromReadFailure(
        ControllerBase controller,
        ILogger? logger,
        Exception exception,
        string? operation = null)
    {
        if (controller == null)
        {
            throw new ArgumentNullException(nameof(controller));
        }

        if (exception == null)
        {
            throw new ArgumentNullException(nameof(exception));
        }

        var traceId = ErrorResponses.ResolveTraceId(controller.HttpContext);
        operation ??= controller.HttpContext?.Request?.Path.Value ?? "request";

        logger?.LogWarning(
            exception,
            "{Operation} degraded: storage unreadable (traceId: {TraceId})",
            operation,
            traceId);

        return Write(controller, StorageUnavailablePayload.ForReadFailure(traceId, exception));
    }

    private static IActionResult Write(ControllerBase controller, StorageUnavailablePayload payload)
    {
        // 让"多久之后再来"变成协议层可机读的信息，而不是只写在正文里等人去解析。
        // 只在真能重试时写：确定性故障（权限/路径/容量）写 Retry-After 等于骗调用方反复来试。
        if (payload.Retryable && payload.RetryAfterSeconds.HasValue)
        {
            controller.Response.Headers.RetryAfter =
                payload.RetryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        return new ObjectResult(payload)
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable,
        };
    }
}
