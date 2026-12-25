// <copyright file="SimpleDomainDelayManager.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using CrawlerFramework.CrawlerInterFaces.Models;

    /// <summary>
    /// 增强的域名延迟管理器，支持动态延迟调整和请求类型感知.
    /// </summary>
    public class SimpleDomainDelayManager : IDomainDelayManager, IAtomicDomainGate
    {
        /// <summary>
        /// 记录每个域名的最后访问时间.
        /// </summary>
        /// <remarks>
        /// 这是"放行时刻"（出队拿到许可的那一刻），作用是**占位**：同一域名在一个间隔内
        /// 只允许一个线程放行，否则并发线程会同时判定可发、把请求一起打出去。
        /// 但站点看到的是两次请求**发出**的间隔 —— 放行到真正发出之间还要过 robots 检查
        /// （首次会实打实下载一次 /robots.txt）、反爬检查、地址校验，这段耗时若不计入，
        /// 站点侧的实际间隔就会小于声明的 Crawl-delay。所以另记一份
        /// <see cref="lastDispatchTimes"/>，间隔判定用两者中更晚的那个。
        /// </remarks>
        private readonly ConcurrentDictionary<string, DateTime> lastAccessTimes = [];

        /// <summary>
        /// 记录每个域名最后一次**实际发出**请求的时间（间隔判定的真实基准）.
        /// </summary>
        private readonly ConcurrentDictionary<string, DateTime> lastDispatchTimes = [];

        /// <summary>
        /// 每个域名一把门控锁，保证“查冷却 + 记录访问”原子完成.
        /// </summary>
        private readonly ConcurrentDictionary<string, object> gateLocks = [];

        /// <summary>
        /// 记录每个域名的延迟时间.
        /// </summary>
        private readonly ConcurrentDictionary<string, TimeSpan> domainDelays = [];

        /// <summary>
        /// 记录每个域名不同请求类型的延迟时间.
        /// </summary>
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, TimeSpan>> domainRequestTypeDelays = [];

        /// <summary>
        /// 默认延迟时间（ticks），可由 <see cref="Configure"/> 或 <see cref="SetDefaultRequestDelay"/> 覆盖.
        /// </summary>
        /// <remarks>
        /// 存 ticks 而不是 <see cref="TimeSpan"/> 字段，是为了能走 <see cref="Volatile"/> 热改：
        /// 请求体可以在运行期下发 requestDelay，取许可的线程必须立刻看到新值。0 即"关闭限速"，
        /// 不再单独维护一个 <c>rateLimitDisabled</c> 标志——两个字段表达同一件事就会有不一致的那一天。
        /// </remarks>
        private long defaultDelayTicks = TimeSpan.FromMilliseconds(1000).Ticks;

        /// <summary>
        /// 最小延迟时间.
        /// </summary>
        private readonly TimeSpan minimumDelay = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// 最大延迟时间.
        /// </summary>
        private readonly TimeSpan maximumDelay = TimeSpan.FromSeconds(10);

        /// <summary>
        /// 动态延迟因子，用于增加延迟时的乘法因子.
        /// </summary>
        private readonly double dynamicDelayFactor = 1.2;

        /// <summary>
        /// 恢复因子，用于减少延迟时的乘法因子.
        /// </summary>
        private readonly double recoveryFactor = 0.9;

        /// <summary>
        /// 记录每个域名的最大并发数.
        /// </summary>
        private readonly ConcurrentDictionary<string, int> domainMaxConcurrency = [];

        /// <summary>
        /// 记录每个域名的当前并发数.
        /// </summary>
        private readonly ConcurrentDictionary<string, int> domainCurrentConcurrency = [];

        /// <summary>
        /// 用于控制并发的锁对象字典.
        /// </summary>
        private readonly ConcurrentDictionary<string, object> concurrencyLocks = [];

        /// <summary>
        /// 默认最大并发数，可由 <see cref="Configure"/> 按配置覆盖.
        /// </summary>
        private int defaultMaxConcurrency = 5;

        /// <summary>
        /// 每个域名的封禁退避状态：连续命中次数、连续成功次数、冷却截止时间.
        /// </summary>
        private readonly ConcurrentDictionary<string, BlockState> blockStates = [];

        /// <summary>
        /// 封禁退避配置，未配置时用默认值（15 秒起、翻倍、600 秒封顶）.
        /// </summary>
        private BlockBackoffConfig blockBackoff = new BlockBackoffConfig();

        /// <summary>
        /// 用配置值覆盖默认延迟与默认每域名并发数；未配置的域名都走这两个默认值.
        /// </summary>
        /// <param name="delay">
        /// 默认请求间隔。等于 <see cref="TimeSpan.Zero"/> 表示关闭每域名限速（唯一开关）；
        /// 负数视为配置错误，退回 1 秒；正数按 [100ms, 10s] 收敛.
        /// </param>
        /// <param name="maxConcurrency">默认每域名并发上限，小于等于 0 时退回 1.</param>
        public void Configure(TimeSpan delay, int maxConcurrency)
        {
            if (delay == TimeSpan.Zero)
            {
                this.StoreDefaultDelay(TimeSpan.Zero);
            }
            else if (delay < TimeSpan.Zero)
            {
                // 负数没有"比不限速还快"的含义，只能当写错了处理：宁可慢，不可失控
                this.StoreDefaultDelay(TimeSpan.FromSeconds(1));
            }
            else
            {
                this.StoreDefaultDelay(this.ClampDelay(delay));
            }

            this.defaultMaxConcurrency = maxConcurrency > 0 ? maxConcurrency : 1;
        }

        /// <summary>
        /// 按本轮请求体设置默认请求间隔，只收紧不放松.
        /// </summary>
        /// <param name="requested">请求体里的 requestDelay.</param>
        /// <returns>实际生效的默认间隔（可能仍是原值）.</returns>
        /// <remarks>
        /// 三个语义都在这里定死了：
        /// 一是"只收紧"——请求体只能把间隔调大，调小一律忽略。限速是安全方向的约束，
        /// 运行期随手把它放宽（甚至放宽到 0）是这类系统最容易出的事故，想放宽请改 appsettings.json。
        /// 二是"0 不是关闭"——<see cref="TimeSpan.Zero"/> 在 DTO 上是默认值，无法区分"没填"和"我想关掉限速"，
        /// 所以这里只当作"没填"：沿用现值。真正关限速仍只有 appsettings.json 的 requestDelay = 0。
        /// 三是钳位复用 <see cref="ClampDelay"/>：[100ms, 10s]。
        /// </remarks>
        public TimeSpan SetDefaultRequestDelay(TimeSpan requested)
        {
            var current = this.DefaultDelay;

            if (requested <= TimeSpan.Zero)
            {
                return current;
            }

            var clamped = this.ClampDelay(requested);
            if (clamped <= current)
            {
                return current;
            }

            this.StoreDefaultDelay(clamped);
            return clamped;
        }

        /// <summary>
        /// 设置默认每域名并发上限（只影响没有单独设置过的域名）.
        /// </summary>
        /// <param name="maxConcurrency">上限，小于等于 0 时按 1 处理.</param>
        /// <remarks>
        /// 并发门控用的是"计数 + 锁"而不是信号量，所以运行期改这个值立刻生效：
        /// 已经跑着的请求不受影响，下一个取许可的请求就按新上限判断。
        /// 超过 64 也按 64 —— 单个域名同时打 64 个连接已经远超任何正常站点的容忍度。
        /// </remarks>
        public void SetDefaultMaxConcurrency(int maxConcurrency)
        {
            int clamped = maxConcurrency <= 0 ? 1 : Math.Min(maxConcurrency, 64);
            Volatile.Write(ref this.defaultMaxConcurrency, clamped);
        }

        /// <summary>
        /// Gets 当前默认请求间隔；<see cref="TimeSpan.Zero"/> 表示限速已关闭.
        /// </summary>
        private TimeSpan DefaultDelay => TimeSpan.FromTicks(Volatile.Read(ref this.defaultDelayTicks));

        /// <summary>
        /// 写入默认请求间隔（ticks 单字段，读写都走 Volatile）.
        /// </summary>
        /// <param name="delay">间隔.</param>
        private void StoreDefaultDelay(TimeSpan delay)
        {
            Volatile.Write(ref this.defaultDelayTicks, delay.Ticks);
        }

        /// <summary>
        /// 覆盖封禁退避参数；配置非法时退回默认值，不让一个坏配置把域名永久冷却.
        /// </summary>
        /// <param name="config">封禁退避配置.</param>
        public void ConfigureBlockBackoff(BlockBackoffConfig? config)
        {
            this.blockBackoff = NormalizeBlockBackoff(config);
        }

        /// <summary>
        /// 上报一次封禁：冷却时长按 base × multiplier^(n-1) 增长，封顶 max.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="minCooldown">站点在 <c>Retry-After</c> 里要求的等待时长，作为冷却下限.</param>
        /// <returns>本次冷却的结算结果.</returns>
        public BlockCooldownOutcome ReportBlock(string domain, TimeSpan? minCooldown = null)
        {
            if (!this.blockBackoff.Enabled || string.IsNullOrEmpty(domain))
            {
                return BlockCooldownOutcome.None;
            }

            var lockObj = this.gateLocks.GetOrAdd(domain, _ => new object());

            lock (lockObj)
            {
                var state = this.blockStates.GetOrAdd(domain, _ => new BlockState());
                state.ConsecutiveBlocks++;
                state.SuccessStreak = 0;

                var configuredSeconds = this.ComputeCooldownSeconds(state.ConsecutiveBlocks);
                var seconds = configuredSeconds;
                var requestedSeconds = minCooldown?.TotalSeconds;
                var clampedByMax = false;

                // 站点说了等多久就等多久——但不能超过自己的上限：不设限等于把"什么时候恢复"
                // 完全交给对方，一个声明 86400 的响应能让整站停一天
                if (requestedSeconds is { } requested && requested > seconds)
                {
                    if (requested > this.blockBackoff.MaxCooldownSeconds)
                    {
                        seconds = this.blockBackoff.MaxCooldownSeconds;
                        clampedByMax = true;
                    }
                    else
                    {
                        seconds = requested;
                    }
                }

                var cooldown = TimeSpan.FromSeconds(seconds);
                var until = DateTime.UtcNow + cooldown;

                if (until > state.CooldownUntil)
                {
                    state.CooldownUntil = until;
                }

                return new BlockCooldownOutcome(cooldown, configuredSeconds, requestedSeconds, clampedByMax);
            }
        }

        /// <summary>
        /// 上报一次成功：累计 RecoverAfterSuccesses 次后把冷却等级降一级.
        /// </summary>
        /// <param name="domain">域名.</param>
        public void ReportSuccess(string domain)
        {
            if (!this.blockBackoff.Enabled || string.IsNullOrEmpty(domain))
            {
                return;
            }

            if (!this.blockStates.TryGetValue(domain, out var state))
            {
                return;
            }

            var lockObj = this.gateLocks.GetOrAdd(domain, _ => new object());

            lock (lockObj)
            {
                if (state.ConsecutiveBlocks == 0)
                {
                    state.SuccessStreak = 0;
                    return;
                }

                state.SuccessStreak++;
                if (state.SuccessStreak >= this.blockBackoff.RecoverAfterSuccesses)
                {
                    state.SuccessStreak = 0;
                    state.ConsecutiveBlocks--;
                }
            }
        }

        /// <summary>
        /// 该域名因封禁剩余多久才能再发请求.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <returns>剩余冷却时间.</returns>
        public TimeSpan GetBlockCooldown(string domain)
        {
            if (!this.blockBackoff.Enabled || string.IsNullOrEmpty(domain))
            {
                return TimeSpan.Zero;
            }

            if (!this.blockStates.TryGetValue(domain, out var state))
            {
                return TimeSpan.Zero;
            }

            // DateTime 是 64 位，读写在 x64 上是原子的，这里只需判断剩余量
            var remaining = state.CooldownUntil - DateTime.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        /// <summary>
        /// 按连续命中次数算冷却秒数.
        /// </summary>
        /// <param name="consecutiveBlocks">连续命中次数（从 1 开始）.</param>
        /// <returns>冷却秒数.</returns>
        private double ComputeCooldownSeconds(int consecutiveBlocks)
        {
            var exponent = Math.Max(0, consecutiveBlocks - 1);
            var seconds = this.blockBackoff.BaseCooldownSeconds * Math.Pow(this.blockBackoff.Multiplier, exponent);
            if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            {
                return this.blockBackoff.MaxCooldownSeconds;
            }

            return Math.Clamp(seconds, this.blockBackoff.BaseCooldownSeconds, this.blockBackoff.MaxCooldownSeconds);
        }

        /// <summary>
        /// 把配置收敛到可用区间：base > 0、max ≥ base、multiplier ≥ 1、恢复阈值 ≥ 1.
        /// </summary>
        /// <param name="config">原始配置.</param>
        /// <returns>收敛后的配置.</returns>
        private static BlockBackoffConfig NormalizeBlockBackoff(BlockBackoffConfig? config)
        {
            var fallback = new BlockBackoffConfig();
            if (config == null)
            {
                return fallback;
            }

            var baseSeconds = config.BaseCooldownSeconds > 0 ? config.BaseCooldownSeconds : fallback.BaseCooldownSeconds;
            var maxSeconds = config.MaxCooldownSeconds > 0 ? config.MaxCooldownSeconds : fallback.MaxCooldownSeconds;
            if (maxSeconds < baseSeconds)
            {
                maxSeconds = baseSeconds;
            }

            return new BlockBackoffConfig
            {
                Enabled = config.Enabled,
                BaseCooldownSeconds = baseSeconds,
                MaxCooldownSeconds = maxSeconds,
                Multiplier = config.Multiplier >= 1.0 ? config.Multiplier : fallback.Multiplier,
                RecoverAfterSuccesses = config.RecoverAfterSuccesses >= 1 ? config.RecoverAfterSuccesses : 1,
            };
        }

        /// <summary>
        /// 距该域名下次可发请求还剩多久，冷却已结束返回 <see cref="TimeSpan.Zero"/>.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <returns>剩余冷却时间.</returns>
        public TimeSpan GetRemainingDelay(string domain, string requestType)
        {
            var blockRemaining = this.GetBlockCooldown(domain);

            var anchor = this.GetLastContact(domain);
            if (anchor is null)
            {
                return blockRemaining;
            }

            var remaining = anchor.Value + this.GetDelayForRequestType(domain, requestType) - DateTime.UtcNow;
            if (remaining < TimeSpan.Zero)
            {
                remaining = TimeSpan.Zero;
            }

            // 封禁冷却通常比常规限速间隔长得多，两者取大，避免被限速值掩盖
            return blockRemaining > remaining ? blockRemaining : remaining;
        }

        /// <summary>
        /// 取该域名"最后接触站点"的时刻：放行时刻与真实发出时刻中更晚的一个。
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <returns>两者都未记录时为 null.</returns>
        /// <remarks>
        /// 间隔必须从"更晚的那个锚点"算：只放出队时间会漏掉放行→发出的耗时，
        /// 只放发出时间又会让"尚未发出"的请求在并发下被重复放行。
        /// </remarks>
        private DateTime? GetLastContact(string domain)
        {
            var hasAccess = this.lastAccessTimes.TryGetValue(domain, out var granted);
            var hasDispatch = this.lastDispatchTimes.TryGetValue(domain, out var dispatched);

            if (hasAccess && hasDispatch)
            {
                return granted > dispatched ? granted : dispatched;
            }

            return hasAccess ? granted : (hasDispatch ? dispatched : null);
        }

        /// <summary>
        /// 检查是否可以处理指定域名的请求.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <returns>如果可以处理则返回true，否则返回false.</returns>
        public Task<bool> CanProcessAsync(string domain)
        {
            return this.CanProcessAsync(domain, "default");
        }

        /// <summary>
        /// 检查是否可以处理指定域名和请求类型的请求.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <returns>如果可以处理则返回true，否则返回false.</returns>
        public Task<bool> CanProcessAsync(string domain, string requestType)
        {
            if (this.GetBlockCooldown(domain) > TimeSpan.Zero)
            {
                return Task.FromResult(false);
            }

            var anchor = this.GetLastContact(domain);
            if (anchor is null)
            {
                return Task.FromResult(true);
            }

            var delay = this.GetDelayForRequestType(domain, requestType);
            var nextAccessTime = anchor.Value + delay;

            return Task.FromResult(DateTime.UtcNow >= nextAccessTime);
        }

        /// <summary>
        /// 记录域名访问时间.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <returns>异步任务.</returns>
        public Task RecordAccessAsync(string domain)
        {
            return this.RecordAccessAsync(domain, "default");
        }

        /// <summary>
        /// 记录域名和请求类型的访问时间.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <returns>异步任务.</returns>
        public Task RecordAccessAsync(string domain, string requestType)
        {
            this.lastAccessTimes[domain] = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        /// <summary>
        /// 记录"请求真的要发出去了"：间隔判定从此锚点起算.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <returns>已完成任务.</returns>
        /// <remarks>
        /// 引擎在调用下载器前紧邻调用它。放行（<see cref="RecordAccessAsync"/>）到发出之间
        /// 还夹着 robots 检查、反爬检查、地址校验，站点看到的是发出间隔，不是放行间隔。
        /// </remarks>
        public Task RecordDispatchAsync(string domain)
        {
            return this.RecordDispatchAsync(domain, "default");
        }

        /// <summary>
        /// 记录"请求真的要发出去了"（带请求类型）.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <returns>已完成任务.</returns>
        public Task RecordDispatchAsync(string domain, string requestType)
        {
            this.lastDispatchTimes[domain] = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        /// <summary>
        /// 原子占用一次请求名额：冷却未结束时返回剩余时间，放行时同步写入访问时间.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <returns>判定结果.</returns>
        public DomainGateDecision TryReserveSlot(string domain, string requestType)
        {
            var lockObj = this.gateLocks.GetOrAdd(domain, _ => new object());

            lock (lockObj)
            {
                // 封禁冷却优先于常规限速：命中过 429 / 反爬的域名整段停手
                var blockRemaining = this.GetBlockCooldown(domain);
                if (blockRemaining > TimeSpan.Zero)
                {
                    return new DomainGateDecision(false, blockRemaining);
                }

                var delay = this.GetDelayForRequestType(domain, requestType);
                var now = DateTime.UtcNow;

                // 锚点取"放行时刻"与"真实发出时刻"中更晚的一个：
                // 前者防并发重复放行，后者保证站点侧看到的间隔不小于 delay
                var anchor = this.GetLastContact(domain);
                if (anchor is not null)
                {
                    var nextAccess = anchor.Value + delay;
                    if (now < nextAccess)
                    {
                        return new DomainGateDecision(false, nextAccess - now);
                    }
                }

                this.lastAccessTimes[domain] = now;
                return new DomainGateDecision(true, TimeSpan.Zero);
            }
        }

        /// <summary>
        /// 设置域名延迟.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="delay">延迟时间.</param>
        public void SetDelay(string domain, TimeSpan delay)
        {
            var clampedDelay = this.ClampDelay(delay);
            this.domainDelays[domain] = clampedDelay;
        }

        /// <summary>
        /// 设置域名特定请求类型的延迟.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <param name="delay">延迟时间.</param>
        public void SetDelay(string domain, string requestType, TimeSpan delay)
        {
            var clampedDelay = this.ClampDelay(delay);
            var requestTypeDelays = this.domainRequestTypeDelays.GetOrAdd(domain, _ => new ConcurrentDictionary<string, TimeSpan>());
            requestTypeDelays[requestType] = clampedDelay;
        }

        /// <summary>
        /// 动态增加域名延迟.
        /// </summary>
        /// <param name="domain">域名.</param>
        public void IncreaseDelay(string domain)
        {
            if (this.domainDelays.TryGetValue(domain, out TimeSpan currentDelay))
            {
                var newDelay = this.ClampDelay(currentDelay * this.dynamicDelayFactor);
                this.domainDelays[domain] = newDelay;
            }
            else
            {
                var newDelay = this.ClampDelay(this.DefaultDelay * this.dynamicDelayFactor);
                this.domainDelays[domain] = newDelay;
            }
        }

        /// <summary>
        /// 动态减少域名延迟（恢复）.
        /// </summary>
        /// <param name="domain">域名.</param>
        public void DecreaseDelay(string domain)
        {
            if (this.domainDelays.TryGetValue(domain, out TimeSpan currentDelay))
            {
                var newDelay = this.ClampDelay(currentDelay * this.recoveryFactor);
                this.domainDelays[domain] = newDelay;
            }
        }

        /// <summary>
        /// 设置域名的最大并发数.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="maxConcurrency">最大并发数.</param>
        public void SetMaxConcurrency(string domain, int maxConcurrency)
        {
            if (maxConcurrency <= 0)
            {
                maxConcurrency = 1;
            }

            this.domainMaxConcurrency[domain] = maxConcurrency;
        }

        /// <summary>
        /// 尝试获取域名的并发许可.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <returns>是否获取到许可.</returns>
        public Task<bool> TryAcquireConcurrencyPermitAsync(string domain)
        {
            // 获取域名的锁对象
            var lockObj = this.concurrencyLocks.GetOrAdd(domain, _ => new object());

            lock (lockObj)
            {
                // 获取当前域名的最大并发数
                int maxConcurrency = this.domainMaxConcurrency.GetValueOrDefault(domain, this.defaultMaxConcurrency);

                // 获取当前并发数
                int currentConcurrency = this.domainCurrentConcurrency.GetValueOrDefault(domain, 0);

                // 检查是否可以获取新的许可
                if (currentConcurrency < maxConcurrency)
                {
                    // 增加当前并发数
                    this.domainCurrentConcurrency[domain] = currentConcurrency + 1;
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            }
        }

        /// <summary>
        /// 释放域名的并发许可.
        /// </summary>
        /// <param name="domain">域名.</param>
        public void ReleaseConcurrencyPermit(string domain)
        {
            // 获取域名的锁对象
            var lockObj = this.concurrencyLocks.GetOrAdd(domain, _ => new object());

            lock (lockObj)
            {
                if (this.domainCurrentConcurrency.TryGetValue(domain, out int currentConcurrency))
                {
                    if (currentConcurrency > 0)
                    {
                        currentConcurrency--;
                        this.domainCurrentConcurrency[domain] = currentConcurrency;
                    }

                    // 如果并发数为0，可以考虑清理
                    if (currentConcurrency == 0)
                    {
                        this.domainCurrentConcurrency.TryRemove(domain, out _);
                    }
                }
            }
        }

        /// <summary>
        /// 获取域名当前的并发数.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <returns>当前并发数.</returns>
        public int GetCurrentConcurrency(string domain)
        {
            return this.domainCurrentConcurrency.GetValueOrDefault(domain, 0);
        }

        /// <summary>
        /// 获取特定域名和请求类型的延迟.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <returns>延迟时间.</returns>
        private TimeSpan GetDelayForRequestType(string domain, string requestType)
        {
            if (this.domainRequestTypeDelays.TryGetValue(domain, out var requestTypeDelays))
            {
                if (requestTypeDelays.TryGetValue(requestType, out TimeSpan typeDelay))
                {
                    return typeDelay;
                }
            }

            // 单独给某个域名设过延迟就以它为准，否则看全局开关有没有被关掉
            if (this.domainDelays.TryGetValue(domain, out var domainDelay))
            {
                return domainDelay;
            }

            return this.DefaultDelay;
        }

        /// <summary>
        /// 限制延迟在最小和最大之间；0 是"关闭限速"的合法值，原样保留.
        /// </summary>
        /// <param name="delay">延迟时间.</param>
        /// <returns>限制后的延迟时间.</returns>
        private TimeSpan ClampDelay(TimeSpan delay)
        {
            if (delay <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            if (delay < this.minimumDelay)
            {
                return this.minimumDelay;
            }

            if (delay > this.maximumDelay)
            {
                return this.maximumDelay;
            }

            return delay;
        }

        /// <summary>
        /// 单个域名的封禁退避状态.
        /// </summary>
        private sealed class BlockState
        {
            /// <summary>
            /// Gets or sets 连续命中封禁的次数，决定冷却等级.
            /// </summary>
            public int ConsecutiveBlocks { get; set; }

            /// <summary>
            /// Gets or sets 当前冷却等级下累计的成功次数.
            /// </summary>
            public int SuccessStreak { get; set; }

            /// <summary>
            /// Gets or sets 冷却截止时间（UTC）.
            /// </summary>
            public DateTime CooldownUntil { get; set; }
        }
    }
}