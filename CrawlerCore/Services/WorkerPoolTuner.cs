// <copyright file="WorkerPoolTuner.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// 工作线程池的伸缩判据（纯函数，便于单测）.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 这些判据原来是写在 <c>MonitorAndAdjustThreadPoolAsync</c> 里的 if/else 加一段统计代码，
    /// 只能靠起引擎等 5 秒采样去间接验证。抽出来之后，"20 条积压该不该扩容""队列空但在途
    /// 还有 2 个该不该缩容"这类问题可以直接断言。
    /// </para>
    /// <para>
    /// 三处边界，都是实测撞出来才定下来的：
    /// <list type="number">
    /// <item>扩容看"每个 worker 名下的积压"，不是队列绝对长度：20 条种子配 2 个 worker 时，
    /// 队列入远低于固定阈值 50，线程池永远长不回去。</item>
    /// <item>缩容要求"在途请求为 0"：队列见底但还有 2 个页面在下载时砍线程，剩下的活只能单线程跑完。</item>
    /// <item>阈值下限放在收敛之后：历史全是 0 时"最大变化幅度"也是 0，高阈值会被压成 0。</item>
    /// </list>
    /// </para>
    /// </remarks>
    public static class WorkerPoolTuner
    {
        /// <summary>
        /// 判断扩容所需的"每线程积压"下限.
        /// </summary>
        public const int MinBacklogPerWorker = 4;

        /// <summary>
        /// 单个采样周期最多增加的线程数.
        /// </summary>
        public const int MaxGrowPerTick = 4;

        /// <summary>
        /// 单个采样周期最多减少的线程数.
        /// </summary>
        public const int MaxShrinkPerTick = 2;

        /// <summary>
        /// 连续多少次采样偏低才允许缩容（滞回）.
        /// </summary>
        public const int ShrinkStreakThreshold = 2;

        /// <summary>
        /// 计算自适应阈值所需的最少历史样本数.
        /// </summary>
        public const int MinHistoryPoints = 10;

        /// <summary>
        /// 阈值允许的变化幅度（相对当前平均值）.
        /// </summary>
        public const double AdaptationSensitivity = 0.3;

        /// <summary>
        /// 按一个采样周期的观测做一次伸缩决策.
        /// </summary>
        /// <param name="queueLength">当前排队请求数.</param>
        /// <param name="currentWorkers">当前存活工作线程数.</param>
        /// <param name="minWorkers">线程数下限.</param>
        /// <param name="maxWorkers">线程数上限（= 调用方要求的并发数）.</param>
        /// <param name="queueThresholdHigh">队列偏高阈值（自适应）.</param>
        /// <param name="queueThresholdLow">队列偏低阈值（自适应）.</param>
        /// <param name="inFlight">当前在途（已出队未完成）请求数.</param>
        /// <param name="lowQueueStreak">此前连续偏低的采样次数.</param>
        /// <returns>本次决策.</returns>
        public static WorkerPoolDecision Decide(
            int queueLength,
            int currentWorkers,
            int minWorkers,
            int maxWorkers,
            int queueThresholdHigh,
            int queueThresholdLow,
            int inFlight,
            int lowQueueStreak)
        {
            int backlogPerWorker = currentWorkers > 0 ? queueLength / currentWorkers : queueLength;

            // 扩容：主判据是"每个 worker 名下的积压"。绝对阈值只作为大盘堆积时的补充条件 ——
            // 它是自适应的，会跟着历史均值走，不能让它单独决定"要不要扩"。
            bool backlogPressure = backlogPerWorker >= MinBacklogPerWorker || queueLength > queueThresholdHigh;

            if (backlogPressure && currentWorkers < maxWorkers)
            {
                int growBy = Math.Min(
                    Math.Min(MaxGrowPerTick, maxWorkers - currentWorkers),
                    Math.Max(1, queueLength / 20));

                if (growBy > 0)
                {
                    return new WorkerPoolDecision(
                        growBy,
                        0,
                        0,
                        $"积压 {queueLength} 条 / {currentWorkers} 个 worker（每个 {backlogPerWorker} 条）");
                }
            }

            // 缩容：队列偏低 + 没有在途请求 + 连续偏低满滞回次数。
            // 少任何一个条件都不该砍线程：队列空往往正是"最后几个页面还在下载"。
            if (queueLength < queueThresholdLow && inFlight == 0 && currentWorkers > minWorkers)
            {
                int streak = lowQueueStreak + 1;
                if (streak >= ShrinkStreakThreshold)
                {
                    return new WorkerPoolDecision(
                        0,
                        Math.Min(MaxShrinkPerTick, currentWorkers - minWorkers),
                        0,
                        $"队列 {queueLength} 条、在途 0，连续 {streak} 次偏低");
                }

                return new WorkerPoolDecision(0, 0, streak, null);
            }

            return WorkerPoolDecision.None;
        }

        /// <summary>
        /// 按队列长度历史重算高/低阈值.
        /// </summary>
        /// <param name="history">队列长度历史.</param>
        /// <param name="minWorkers">线程数下限.</param>
        /// <param name="maxWorkers">线程数上限.</param>
        /// <param name="high">高阈值.</param>
        /// <param name="low">低阈值.</param>
        /// <returns>样本足够并算出结果返回 true.</returns>
        public static bool TryComputeThresholds(
            IReadOnlyCollection<int> history,
            int minWorkers,
            int maxWorkers,
            out int high,
            out int low)
        {
            high = 0;
            low = 0;

            if (history == null || history.Count < MinHistoryPoints)
            {
                return false;
            }

            var samples = history.ToArray();
            int average = (int)samples.Average();
            double variance = samples.Select(x => Math.Pow(x - average, 2)).Average();
            double stdDev = Math.Sqrt(variance);

            high = (int)Math.Max(minWorkers * 2, average + (stdDev * 1.5));
            low = (int)Math.Max(5, average - (stdDev * 0.5));

            high = Math.Min(high, maxWorkers * 10);
            low = Math.Max(low, 1);

            // 限制单次变化幅度，避免阈值频繁大幅波动
            int maxChange = (int)(average * AdaptationSensitivity);
            high = Math.Min(high, average + maxChange);
            low = Math.Max(low, average - maxChange);

            // 下限必须放在收敛之后：历史全 0 时 maxChange 也是 0，上面会把高阈值压成 0，
            // 而"队列长度 > 0"永远成立，等于把高阈值这道闸门拆掉
            high = Math.Max(minWorkers * 2, high);
            if (low > high)
            {
                low = high;
            }

            return true;
        }
    }
}
