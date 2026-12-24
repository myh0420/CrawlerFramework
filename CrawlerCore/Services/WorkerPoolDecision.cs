// <copyright file="WorkerPoolDecision.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services
{
    /// <summary>
    /// 一个采样周期内工作线程池的伸缩决策.
    /// </summary>
    /// <param name="GrowBy">要增加的线程数，0 表示不增.</param>
    /// <param name="ShrinkBy">要减少的线程数，0 表示不减.</param>
    /// <param name="NextLowQueueStreak">留给下一个周期的"连续偏低"计数.</param>
    /// <param name="Reason">决策依据，用于日志；不增不减时为 null.</param>
    public readonly record struct WorkerPoolDecision(
        int GrowBy,
        int ShrinkBy,
        int NextLowQueueStreak,
        string? Reason)
    {
        /// <summary>
        /// 不动.
        /// </summary>
        public static readonly WorkerPoolDecision None = new (0, 0, 0, null);
    }
}
