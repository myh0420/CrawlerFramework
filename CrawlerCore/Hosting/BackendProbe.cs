// <copyright file="BackendProbe.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;

namespace CrawlerFramework.CrawlerCore.Hosting;

/// <summary>
/// 桌面壳判断"端口上有没有人""那个人是不是我们的后端"的两条探测规则。
///
/// <para>
/// 和 <see cref="DesktopBackendLocator"/> 一样放在 CrawlerCore，是为了让 CI 能覆盖：
/// 壳是 <c>net9.0-windows</c> 的界面程序集，测试项目引用不了它。这两条探测决定了启动链上
/// "复用已在跑的后端"还是"再拉一个实例"，判错的后果是白等 120 秒超时，所以必须钉住。
/// </para>
/// </summary>
public static class BackendProbe
{
    /// <summary>后端健康检查路径。</summary>
    public const string HealthPath = "/health";

    /// <summary>
    /// 端口上是否有东西在监听（不判断是谁）。
    /// </summary>
    /// <param name="port">要探测的端口。</param>
    /// <param name="timeout">单次连接的上限。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>有东西在听返回 true。</returns>
    /// <remarks>
    /// 超时不是"异常"而是结论：探的是本机回环，正常结果（连上或 RST 拒绝）都在毫秒级返回；
    /// 拖到超时说明这个端口在静默丢包（本机 5000 就是这样），那本来也等于"没人听"。
    /// </remarks>
    public static async Task<bool> IsPortListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();

            // ConnectAsync 返回 ValueTask，没有 WaitAsync 重载，先转 Task 再加超时
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken)
                .AsTask()
                .WaitAsync(timeout, cancellationToken)
                .ConfigureAwait(false);

            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 端口上的服务是不是我们自己的后端：认 <c>/health</c> 顶层的 <c>status</c>，而不是"端口通不通"。
    /// </summary>
    /// <param name="port">要探测的端口。</param>
    /// <param name="httpClient">复用的 HttpClient（壳里是进程级静态实例）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>确认是本产品后端且已就绪返回 true。</returns>
    /// <remarks>
    /// <para>
    /// 只认 <c>healthy</c>：<c>/health</c> 在初始化期报 <c>starting</c>、能力降级时报 <c>degraded</c>，
    /// 两者都不该被壳当成"可以连"。所以这里必须读"顶层 status"，不能全文搜关键字 ——
    /// 响应里 <c>capabilities</c> 数组的每一项也有自己的 <c>status</c>，全文搜会误判。
    /// </para>
    /// </remarks>
    public static async Task<bool> IsBackendHealthyAsync(int port, HttpClient httpClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        try
        {
            using var response = await httpClient
                .GetAsync($"http://127.0.0.1:{port}{HealthPath}", cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return HasHealthyStatus(body);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 解析 <c>/health</c> 响应体，判断顶层 <c>status</c> 是否为 <c>healthy</c>。
    /// </summary>
    /// <param name="body">响应体（期望是 JSON 对象）。</param>
    /// <returns>顶层 status 为 healthy 返回 true。</returns>
    private static bool HasHealthyStatus(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!document.RootElement.TryGetProperty("status", out var status))
            {
                return false;
            }

            return status.ValueKind == JsonValueKind.String
                && string.Equals(status.GetString(), "healthy", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            // 拿到的不是 JSON（错误页、代理返回的 HTML）：这不是我们的后端
            return false;
        }
    }
}
