// <copyright file="StorageGateResponse.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerMonitor.Services;

using System.Globalization;
using CrawlerFramework.CrawlerCore.Services;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// 把 <see cref="StorageReadinessGate"/> 的判定翻译成统一的 HTTP 响应.
/// </summary>
/// <remarks>
/// 存在的理由：读端点不止一个控制器（<c>MonitorController</c>、<c>ExportController</c>），
/// 如果各自拼 503 正文和 <c>Retry-After</c>，迟早会出现"同一个状态两种说法"。
/// 这里只负责 HTTP 形态，判定本身仍是那个可单测的纯函数.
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

        // 让"多久之后再来"变成协议层可机读的信息，而不是只写在正文里等人去解析
        controller.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);

        return new ObjectResult(new
        {
            error = decision.Message,
            storageReady = false,
            storageState = decision.State,
            storageInitSeconds = decision.InitSeconds,
            retryAfterSeconds = decision.RetryAfterSeconds,
            hint = "读端点在存储初始化期间直接答 503，不再排队等初始化锁；/status、/health、/ready 随时可答。",
        })
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable,
        };
    }
}
