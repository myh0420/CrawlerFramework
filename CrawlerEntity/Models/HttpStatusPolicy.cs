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

    /// <summary>
    /// 在第 85 项引入的「本轮白名单」下判断某个状态码是否值得重试。
    /// </summary>
    /// <param name="statusCode">HTTP 状态码；0 或负数表示没有拿到响应。</param>
    /// <param name="retryableStatusCodes">
    /// 本轮的白名单，写法见 <see cref="IsRetryableItem"/>；null 或空数组表示「没表态」。
    /// </param>
    /// <returns>true 表示值得重试。</returns>
    /// <remarks>
    /// <para>
    /// 两种语义并存是这里唯一的设计难点。配置里的 <c>retryableStatusCodes</c> 是<b>白名单</b>
    /// （<c>["5xx","429","408"]</c> = 只有这些才重试），而升级前的判据是<b>黑名单</b>
    /// （400/404/405/410/413/422 不重试，其余全重试）。两者在 403、451 这类码上结论相反。
    /// </para>
    /// <para>
    /// 取舍是：<b>没表态就沿用黑名单，显式表态就按白名单</b>。这样不写这项配置的部署升级后
    /// 行为一模一样（<see cref="Configuration.RetryPolicy.RetryableStatusCodes"/> 的默认值因此改成了空数组），
    /// 而一旦写了白名单，用户就是明确要求按他给的集合来 —— 包括把 404 列进去（那确实是他要的）。
    /// </para>
    /// <para>
    /// 状态码 0 不受白名单约束：那不是「HTTP 层回了个不该重试的答复」，而是「请求根本没到 HTTP 层」
    /// （DNS 失败、连接被拒、超时）。白名单描述的是 HTTP 状态码，管不到这种情形，一律按可重试处理 ——
    /// 否则一条 <c>["5xx"]</c> 会把所有网络抖动判成永久失败，比不配更糟。
    /// </para>
    /// <para>
    /// 整张表都是坏值（写错、乱填）时退回黑名单，不把「配错了」变成「全都不重试」。
    /// </para>
    /// </remarks>
    public static bool IsRetryable(int statusCode, IReadOnlyList<string>? retryableStatusCodes)
    {
        if (retryableStatusCodes is not { Count: > 0 })
        {
            return !IsPermanentFailure(statusCode);
        }

        if (statusCode <= 0)
        {
            return true;
        }

        var validItems = 0;
        foreach (var raw in retryableStatusCodes)
        {
            if (!TryParseItem(raw, out var exactCode, out var classDigit))
            {
                continue;
            }

            validItems++;

            if (exactCode == statusCode)
            {
                return true;
            }

            if (classDigit > 0 && statusCode / 100 == classDigit)
            {
                return true;
            }
        }

        return validItems == 0 && !IsPermanentFailure(statusCode);
    }

    /// <summary>
    /// 解释白名单里的一项。合法写法只有两种：三位具体码（<c>"403"</c>）与一位数字加两个 x 的段（<c>"5xx"</c>）。
    /// </summary>
    /// <param name="raw">原始字符串。</param>
    /// <param name="exactCode">具体码；不是具体码时为 0。</param>
    /// <param name="classDigit">段号（1~5）；不是段写法时为 0。</param>
    /// <returns>true 表示这一项能被理解。</returns>
    /// <remarks>
    /// 不支持的写法（<c>"5XX-599"</c>、<c>"500-599"</c>、<c>"5x"</c>、空串）一律判为坏值并跳过，
    /// 不做「猜他想写什么」。范围写法看起来很像，但猜错方向的代价是「该重试的没重试」，
    /// 而白名单的洞不会报错，只会表现为「这一页莫名其妙失败了」。
    /// </remarks>
    public static bool IsRetryableItem(string? raw)
    {
        return TryParseItem(raw, out _, out _);
    }

    private static bool TryParseItem(string? raw, out int exactCode, out int classDigit)
    {
        exactCode = 0;
        classDigit = 0;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var token = raw.Trim();
        if (token.Length != 3 || token[0] is < '1' or > '5')
        {
            return false;
        }

        if (token[1] is 'x' or 'X' && token[2] is 'x' or 'X')
        {
            classDigit = token[0] - '0';
            return true;
        }

        if (char.IsAsciiDigit(token[1]) && char.IsAsciiDigit(token[2]))
        {
            exactCode = ((token[0] - '0') * 100) + ((token[1] - '0') * 10) + (token[2] - '0');
            return true;
        }

        return false;
    }
}
