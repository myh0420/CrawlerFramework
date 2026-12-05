namespace CrawlerFramework.CrawlerMonitor.Filters;

using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

/// <summary>
/// 只允许本机回环地址调用.
/// 监控站默认没有任何鉴权，写操作（启停爬虫、加种子、删数据）必须挡住外部来源，
/// 避免同网段任何人一个 POST 就能停掉任务或灌数据.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class LoopbackOnlyAttribute : ActionFilterAttribute
{
    /// <summary>
    /// 在动作执行前校验来源地址.
    /// </summary>
    /// <param name="context">动作执行上下文.</param>
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var remote = context.HttpContext.Connection.RemoteIpAddress;

        if (remote != null && IPAddress.IsLoopback(remote))
        {
            base.OnActionExecuting(context);
            return;
        }

        context.Result = new ObjectResult(new
        {
            error = "Forbidden",
            message = "该操作仅允许在本机调用；如需远程管理，请在前面加带鉴权的反向代理。",
            remote = remote?.ToString() ?? "unknown",
        })
        {
            StatusCode = StatusCodes.Status403Forbidden,
        };
    }
}