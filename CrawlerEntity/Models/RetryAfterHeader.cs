// <copyright file="RetryAfterHeader.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Models;

using System;
using System.Globalization;

/// <summary>
/// 解析 HTTP <c>Retry-After</c> 响应头：两种合法写法都要认，统一折成"还要等多少秒".
/// </summary>
/// <remarks>
/// <para>
/// RFC 9110 允许两种形式：delta-seconds（<c>Retry-After: 120</c>）与 HTTP-date
/// （<c>Retry-After: Wed, 21 Oct 2015 07:28:00 GMT</c>）。抓取框架要的是前者那种"秒数"，
/// 所以日期形式在这里按当前 UTC 时间做差。
/// </para>
/// <para>
/// 刻意不在这里收敛上限：域名冷却受 <c>MaxCooldownSeconds</c> 约束、下载器内部重试有自己
/// 的封顶，两处口径不同。解析层只回答"站点要求等多久"，怎么截断由各自的使用者决定并写清楚。
/// </para>
/// </remarks>
public static class RetryAfterHeader
{
    /// <summary>
    /// 解析 <c>Retry-After</c> 的值.
    /// </summary>
    /// <param name="rawValue">响应头原始值.</param>
    /// <param name="seconds">解析出的等待秒数（只有返回 true 时有效）.</param>
    /// <returns>解析成功返回 true；空值、非法值、已过期返回 false.</returns>
    public static bool TryParse(string? rawValue, out double seconds)
    {
        seconds = 0;

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var value = rawValue.Trim();

        // 先按 delta-seconds 解析：数字形式不该交给日期解析器去猜
        if (double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var delta))
        {
            if (double.IsNaN(delta) || double.IsInfinity(delta) || delta <= 0)
            {
                return false;
            }

            seconds = delta;
            return true;
        }

        if (DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var retryAt))
        {
            var wait = (retryAt - DateTimeOffset.UtcNow).TotalSeconds;
            if (double.IsNaN(wait) || wait <= 0)
            {
                // 时间点已经过去了：站点要的是"现在就重试"，没有额外约束
                return false;
            }

            seconds = wait;
            return true;
        }

        return false;
    }
}
