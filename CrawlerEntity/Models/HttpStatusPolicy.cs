// CrawlerEntity/Models/HttpStatusPolicy.cs
namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// HTTP 状态码的可重试性判定，供下载器重试逻辑、调度器失败处理与浏览器兜底共用。
/// </summary>
public static class HttpStatusPolicy
{
    /// <summary>
    /// 确定性失败的状态码：资源不存在或请求本身不合法，重试与浏览器重放都不会改变结果。
    /// </summary>
    /// <remarks>
    /// 401/403/429 不在此列：它们通常由鉴权、反爬或限流造成，换代理或换浏览器往往能通过。
    /// </remarks>
    private static readonly HashSet<int> PermanentFailureStatusCodes = [400, 404, 405, 410, 413, 422];

    /// <summary>
    /// 判断状态码是否属于"重试无意义"的确定性失败。
    /// </summary>
    /// <param name="statusCode">HTTP 状态码；0 表示没有拿到响应。</param>
    /// <returns>true 表示不该再重试。</returns>
    public static bool IsPermanentFailure(int statusCode)
    {
        return statusCode > 0 && PermanentFailureStatusCodes.Contains(statusCode);
    }
}