// <copyright file="BlockBackoffConfig.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    /// <summary>
    /// 封禁驱动的域名退避配置：一旦某个域名返回 429 / 命中反爬拦截，就整段冷却该域名，
    /// 连续命中时冷却时长按倍数增长，恢复正常一段时间后逐级回落.
    /// </summary>
    /// <remarks>
    /// 和 <see cref="RetryPolicyConfig"/> 的区别：重试策略是"这一个 URL 要不要再试"，
    /// 这里是"这个域名整体先别打了"，避免被封后仍按原速率铺满队列。
    /// </remarks>
    public class BlockBackoffConfig
    {
        /// <summary>
        /// Gets or sets a value indicating whether 是否启用封禁驱动的域名退避.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Gets or sets 首次命中封禁时的冷却秒数.
        /// </summary>
        public double BaseCooldownSeconds { get; set; } = 15;

        /// <summary>
        /// Gets or sets 冷却时长上限（秒），连续命中也不会超过该值.
        /// </summary>
        public double MaxCooldownSeconds { get; set; } = 600;

        /// <summary>
        /// Gets or sets 连续命中时冷却时长的增长倍数.
        /// </summary>
        public double Multiplier { get; set; } = 2.0;

        /// <summary>
        /// Gets or sets 恢复正常后需要多少次成功请求，才把冷却等级降一级.
        /// </summary>
        /// <remarks>
        /// 不按"一次成功就清零"处理：被封刚解封时往往还有零星 429，
        /// 清零会导致冷却等级在 0/1 之间来回抖动，速率忽快忽慢。
        /// </remarks>
        public int RecoverAfterSuccesses { get; set; } = 3;
    }
}