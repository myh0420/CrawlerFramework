// <copyright file="MaintenanceConfirmationStore.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Services
{
    using System.Collections.Concurrent;
    using System.Security.Cryptography;

    /// <summary>
    /// 破坏性运维动作的二次确认令牌：先换令牌，再带令牌执行.
    /// </summary>
    /// <remarks>
    /// <para>存在的理由：<c>dryRun=false</c> 的清理/裁剪（以及 <c>allowEmptyReferenceSet=true</c> 这种
    /// "引用集为空也照删"的开关）如果只是一个查询参数，它会被写进脚本、被复制粘贴、被前端按钮直接带上，等于没有闸。
    /// 换成"先发一个短命令牌、执行时必须带回来"之后，至少要求调用方在两件事之间走一趟，
    /// 且令牌绑定了本次操作范围（对象 + 删除规模）、只能使用一次。</para>
    /// <para>它不防"决心要删的人"：拿到令牌的人本来就能删。它防的是"顺手"/"复制粘贴"/"脚本默认值"这类无意触发。</para>
    /// <para>令牌只存在进程内存里：进程重启即全部失效，多实例之间不共享——这是有意的，重放窗口越短越好。</para>
    /// </remarks>
    public sealed class MaintenanceConfirmationStore
    {
        /// <summary>
        /// 默认令牌有效期.
        /// </summary>
        public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);

        /// <summary>
        /// 同时保留的令牌上限，超出时先清过期、再丢最早到期的.
        /// </summary>
        private const int MaxEntries = 32;

        private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

        private readonly Func<DateTimeOffset> clock;

        private readonly TimeSpan lifetime;

        /// <summary>
        /// Initializes a new instance of the <see cref="MaintenanceConfirmationStore"/> class.
        /// </summary>
        /// <param name="clock">当前时间来源，测试可注入.</param>
        /// <param name="lifetime">令牌有效期，为空时取 <see cref="DefaultLifetime"/>.</param>
        public MaintenanceConfirmationStore(Func<DateTimeOffset>? clock = null, TimeSpan? lifetime = null)
        {
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
            this.lifetime = lifetime ?? DefaultLifetime;
            if (this.lifetime <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(lifetime), "令牌有效期必须为正");
            }
        }

        /// <summary>
        /// Gets 令牌有效期（端点用它回显 expiresInSeconds）.
        /// </summary>
        public TimeSpan Lifetime => this.lifetime;

        /// <summary>
        /// 签发一个令牌.
        /// </summary>
        /// <param name="scope">令牌绑定的操作范围，执行时必须完全一致.</param>
        /// <returns>令牌字符串.</returns>
        public string Issue(string scope)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scope);

            var now = this.clock();
            this.PurgeExpired(now);

            // 上限只是兜底：正常维护流程里同时存在的令牌不会超过一两个
            if (this.entries.Count >= MaxEntries)
            {
                var oldest = this.entries.OrderBy(pair => pair.Value.ExpiresAt).FirstOrDefault();
                if (!string.IsNullOrEmpty(oldest.Key))
                {
                    this.entries.TryRemove(oldest.Key, out _);
                }
            }

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            this.entries[token] = new Entry(scope, now + this.lifetime);
            return token;
        }

        /// <summary>
        /// 校验并消费一个令牌（成功即失效）.
        /// </summary>
        /// <param name="token">调用方带回的令牌.</param>
        /// <param name="scope">本次操作范围.</param>
        /// <param name="error">失败原因，成功时为 null.</param>
        /// <returns>是否通过.</returns>
        public bool TryConsume(string? token, string scope, out string? error)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                error = "缺少确认令牌：先不带 confirmToken 调用一次换取，再带回来执行";
                return false;
            }

            if (!this.entries.TryRemove(token.Trim(), out var entry))
            {
                error = "确认令牌无效或已被使用：令牌一次性有效，过期或重启后需重新获取";
                return false;
            }

            if (entry.ExpiresAt <= this.clock())
            {
                error = $"确认令牌已过期（有效期 {(int)this.lifetime.TotalSeconds} 秒），请重新获取";
                return false;
            }

            if (!string.Equals(entry.Scope, scope, StringComparison.Ordinal))
            {
                // 令牌已经移除了：范围不符也算作废，避免同一个令牌换范围重试
                error = "确认令牌与本次操作不匹配：令牌绑定操作对象与删除规模（days / max），改了任一项需重新获取";
                return false;
            }

            error = null;
            return true;
        }

        private void PurgeExpired(DateTimeOffset now)
        {
            foreach (var pair in this.entries)
            {
                if (pair.Value.ExpiresAt <= now)
                {
                    this.entries.TryRemove(pair.Key, out _);
                }
            }
        }

        private sealed record Entry(string Scope, DateTimeOffset ExpiresAt);
    }
}