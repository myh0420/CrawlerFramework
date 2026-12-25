namespace CrawlerFramework.CrawlerCore.Validation;

/// <summary>
/// 种子 URL 的入口校验：不合法的种子在进队列前就拒掉，而不是排进队列、等下载器失败再进死信.
/// </summary>
/// <remarks>
/// <para>
/// 以前 <c>POST /api/Monitor/control/start</c> 传 <c>seedUrls: ["notaurl"]</c> 会返回 200
/// <c>{"message":"Crawler started successfully"}</c>：字符串被原样塞进 <c>CrawlRequest.Url</c>，
/// 下载器解析不出主机名、失败、重投、进死信，面板上看到的是"启动成功 + 一条 Unknown 失败"。
/// 对调用方而言这是**谎报成功**：请求本身有错，应该在入口就告诉他哪里错了。
/// </para>
/// <para>
/// 校验放在引擎的 <c>AddSeedUrlsAsync</c> 里而不是只在控制器里，这样 CLI、DI 直接调用、
/// 以及请求体 <c>seedUrls</c> 走的那条路径都过同一道关。抛 <see cref="ArgumentException"/>：
/// 它属于 <c>ErrorTextPolicy</c> 的 <c>User</c> 档，控制器会把它译成 400 而不是 500。
/// </para>
/// </remarks>
public static class SeedUrlValidator
{
    /// <summary>
    /// 校验并规整种子列表：去空白、去重，非法条目直接抛.
    /// </summary>
    /// <param name="urls">原始种子（允许为 null 或空集合，表示"这次不带种子"）.</param>
    /// <returns>可直接入队的种子列表；顺序按首次出现.</returns>
    /// <exception cref="ArgumentException">存在空条目、非绝对 URL、或协议不是 http/https 的条目.</exception>
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? urls)
    {
        if (urls == null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = -1;

        foreach (var raw in urls)
        {
            index++;
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException($"seedUrls[{index}]：种子 URL 不能为空");
            }

            var trimmed = raw.Trim();

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                throw new ArgumentException($"seedUrls[{index}]：不是合法的绝对 URL（需要 http:// 或 https:// 开头）：{trimmed}");
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"seedUrls[{index}]：只支持 http/https，收到 {uri.Scheme}：{trimmed}");
            }

            if (string.IsNullOrEmpty(uri.Host))
            {
                throw new ArgumentException($"seedUrls[{index}]：缺少主机名：{trimmed}");
            }

            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }
}
