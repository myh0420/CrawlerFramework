// <copyright file="ConfigWatchDelay.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services;

/// <summary>
/// 分段等待，期间盯着某个配置值有没有被改；一变就提前结束等待.
/// </summary>
/// <remarks>
/// <para>
/// 解决的是「配置热重载生效了，观察到的却是改了没用」：后台任务按旧周期
/// <c>Task.Delay(interval)</c> 一觉睡到底，把巡检间隔从 30 分钟改成 1 分钟，
/// 仍要等满 30 分钟才用上新值 —— 用户看到的不是"30 分钟后生效"，而是"没生效"。
/// </para>
/// <para>
/// 分段重读的代价是一次内存里的配置读取（每片一次），换的是最坏延迟从「旧周期」
/// 降到「一片」。
/// </para>
/// </remarks>
public static class ConfigWatchDelay
{
    /// <summary>
    /// 默认重读粒度：30 秒.
    /// </summary>
    public static readonly TimeSpan DefaultSlice = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 分段等待，直到到时、配置变化或收到取消.
    /// </summary>
    /// <typeparam name="T">被监视的配置值类型（需可比较）.</typeparam>
    /// <param name="delay">期望等待的总时长.</param>
    /// <param name="watched">进入等待时的配置值.</param>
    /// <param name="read">读取当前配置值.</param>
    /// <param name="slice">单片最长等待时长；<c>null</c> 用 <see cref="DefaultSlice"/>.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <param name="onChanged">检测到变化时的回调，参数为（旧值, 新值）.</param>
    /// <returns>应继续下一轮为 <c>true</c>；收到取消为 <c>false</c>.</returns>
    public static async Task<bool> WaitAsync<T>(
        TimeSpan delay,
        T watched,
        Func<T> read,
        TimeSpan? slice,
        CancellationToken cancellationToken,
        Action<T, T>? onChanged = null)
        where T : IEquatable<T>
    {
        var step = slice is { Ticks: > 0 } custom ? custom : DefaultSlice;
        var deadline = DateTime.UtcNow + delay;

        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return true;
            }

            var wait = remaining < step ? remaining : step;
            try
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            var current = read();
            if (!EqualityComparer<T>.Default.Equals(current, watched))
            {
                onChanged?.Invoke(watched, current);
                return true;
            }
        }
    }
}
