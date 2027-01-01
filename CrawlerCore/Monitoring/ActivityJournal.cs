// <copyright file="ActivityJournal.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Monitoring
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// 一条活动记录：抓完一页、一次错误、发现一批链接、一次状态迁移.
    /// <para>
    /// 字段刻意做成"结构化"而不是成品中文：文案只有一份，在前端由同一个函数渲染，
    /// 实时事件与历史回溯走同一套措辞，不会出现"推过来的和补出来的说法不一样"。
    /// </para>
    /// </summary>
    /// <param name="At">发生时间（UTC）.</param>
    /// <param name="Kind">种类：completed / error / discovered / status.</param>
    /// <param name="Url">相关网址；状态迁移这类没有网址时为空串.</param>
    /// <param name="Detail">错误类型 / 状态迁移的源状态 / 发现来源页.</param>
    /// <param name="Message">错误消息 / 状态消息.</param>
    /// <param name="ContentLength">完成时的内容长度；发现事件里放"本条共发现几个".</param>
    /// <param name="Count">发现的新增数；状态迁移里放目标状态枚举值.</param>
    public sealed record ActivityEntry(
        DateTimeOffset At,
        string Kind,
        string Url,
        string Detail,
        string Message,
        int ContentLength,
        int Count);

    /// <summary>
    /// 进程内的活动环形缓冲.
    /// <para>
    /// 存在的理由：页面后开（刷新、换窗口、桌面壳重启）时，「最近活动」原本永远是空的——
    /// 那些行只由 SignalR 实时推来，没有回溯来源；而旁边的「已抓取网址」能从
    /// <c>statistics.recentUrls</c> 铺出历史。两边一个有一个没有，看着像日志坏了。
    /// </para>
    /// <para>
    /// 只活在进程内、不落盘：它服务的是"我刚打开这个窗口，刚才发生了什么"，
    /// 不是审计。进程重启后清空是正确的语义（重启前的事在 logs 文件里）。
    /// </para>
    /// </summary>
    public sealed class ActivityJournal
    {
        /// <summary>默认容量：够铺满一屏还能往回翻，又不至于把内存当硬盘用.</summary>
        public const int DefaultCapacity = 200;

        /// <summary>允许的最小容量.</summary>
        public const int MinCapacity = 1;

        private readonly object gate = new();

        private readonly ActivityEntry[] ring;

        private int next;

        private int size;

        /// <summary>
        /// Initializes a new instance of the <see cref="ActivityJournal"/> class.
        /// </summary>
        public ActivityJournal()
            : this(DefaultCapacity)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ActivityJournal"/> class.
        /// </summary>
        /// <param name="capacity">保留的最大条数；小于 <see cref="MinCapacity"/> 时按 1 处理.</param>
        public ActivityJournal(int capacity)
        {
            this.Capacity = capacity < MinCapacity ? MinCapacity : capacity;
            this.ring = new ActivityEntry[this.Capacity];
        }

        /// <summary>Gets 保留的最大条数.</summary>
        public int Capacity { get; }

        /// <summary>Gets 当前有效条数（不超过 <see cref="Capacity"/>）.</summary>
        public int Count
        {
            get
            {
                lock (this.gate)
                {
                    return this.size;
                }
            }
        }

        /// <summary>
        /// 记一条。满了就覆盖最老的那条（环形），不做"满了就丢新的"——最近的事更要紧.
        /// </summary>
        /// <param name="entry">活动记录.</param>
        public void Record(ActivityEntry entry)
        {
            if (entry == null)
            {
                return;
            }

            lock (this.gate)
            {
                this.ring[this.next] = entry;
                this.next = (this.next + 1) % this.Capacity;
                if (this.size < this.Capacity)
                {
                    this.size++;
                }
            }
        }

        /// <summary>
        /// 取最近的 <paramref name="top"/> 条，按时间升序（最老的在前），方便前端从上往下追加.
        /// </summary>
        /// <param name="top">要几条；小于等于 0 返回空，超过现有条数就返回全部.</param>
        /// <returns>活动记录，最老的在前.</returns>
        public IReadOnlyList<ActivityEntry> Recent(int top)
        {
            if (top <= 0)
            {
                return Array.Empty<ActivityEntry>();
            }

            lock (this.gate)
            {
                var take = Math.Min(top, this.size);
                if (take == 0)
                {
                    return Array.Empty<ActivityEntry>();
                }

                var result = new ActivityEntry[take];

                // 最新一条在 next-1，往前数 take 条
                var start = (this.next - take + this.Capacity) % this.Capacity;
                for (var i = 0; i < take; i++)
                {
                    result[i] = this.ring[(start + i) % this.Capacity];
                }

                return result;
            }
        }
    }
}
