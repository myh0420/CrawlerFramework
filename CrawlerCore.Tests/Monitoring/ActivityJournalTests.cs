// <copyright file="ActivityJournalTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Monitoring
{
    using System;
    using System.Linq;
    using System.Threading.Tasks;
    using CrawlerFramework.CrawlerCore.Monitoring;
    using Xunit;

    /// <summary>
    /// <see cref="ActivityJournal"/> 的单元测试.
    /// <para>
    /// 这块逻辑服务的是"页面后开能不能看到刚才发生了什么"。它错了不会崩，只会让日志默默少几行——
    /// 正是那种没人会立刻发现、但用户会以为"日志坏了"的错。所以边界都钉住。
    /// </para>
    /// </summary>
    public class ActivityJournalTests
    {
        private static ActivityEntry Make(string kind, int i) =>
            new ActivityEntry(
                new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(i),
                kind,
                $"http://example.test/{i}",
                string.Empty,
                string.Empty,
                i * 100,
                i);

        [Fact]
        public void Recent_ReturnsEmpty_WhenNothingRecorded()
        {
            var journal = new ActivityJournal(10);

            Assert.Equal(0, journal.Count);
            Assert.Empty(journal.Recent(5));
        }

        [Fact]
        public void Recent_ReturnsOldestFirst_SoFrontendCanAppendInOrder()
        {
            var journal = new ActivityJournal(10);
            for (var i = 0; i < 3; i++)
            {
                journal.Record(Make("completed", i));
            }

            var got = journal.Recent(3);

            Assert.Equal(3, got.Count);
            Assert.Equal("http://example.test/0", got[0].Url);
            Assert.Equal("http://example.test/2", got[2].Url);
        }

        [Fact]
        public void Recent_TakesTheNewestOnes_NotTheOldest()
        {
            var journal = new ActivityJournal(10);
            for (var i = 0; i < 6; i++)
            {
                journal.Record(Make("completed", i));
            }

            var got = journal.Recent(2);

            Assert.Equal(2, got.Count);
            Assert.Equal("http://example.test/4", got[0].Url);
            Assert.Equal("http://example.test/5", got[1].Url);
        }

        [Fact]
        public void Record_DropsOldest_WhenCapacityExceeded()
        {
            // 满了覆盖最老的：最近的事更要紧，不能"满了就不记新的"
            var journal = new ActivityJournal(3);
            for (var i = 0; i < 5; i++)
            {
                journal.Record(Make("completed", i));
            }

            Assert.Equal(3, journal.Count);

            var got = journal.Recent(3);
            Assert.Equal(3, got.Count);
            Assert.Equal("http://example.test/2", got[0].Url);
            Assert.Equal("http://example.test/4", got[2].Url);
        }

        [Fact]
        public void Recent_ClampsTop_LargerThanAvailable()
        {
            var journal = new ActivityJournal(10);
            journal.Record(Make("completed", 0));

            Assert.Single(journal.Recent(60));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public void Recent_ReturnsEmpty_ForNonPositiveTop(int top)
        {
            var journal = new ActivityJournal(10);
            journal.Record(Make("completed", 0));

            Assert.Empty(journal.Recent(top));
        }

        [Fact]
        public void Constructor_ClampsCapacity_ToAtLeastOne()
        {
            var journal = new ActivityJournal(0);

            Assert.Equal(ActivityJournal.MinCapacity, journal.Capacity);

            journal.Record(Make("completed", 0));
            journal.Record(Make("completed", 1));

            Assert.Equal(1, journal.Count);
            Assert.Equal("http://example.test/1", journal.Recent(1)[0].Url);
        }

        [Fact]
        public void Record_IgnoresNull()
        {
            var journal = new ActivityJournal(10);

            journal.Record(null!);

            Assert.Equal(0, journal.Count);
        }

        [Fact]
        public void ConcurrentWriters_DoNotLoseEntries()
        {
            // 四个引擎事件各自异步写，写进来不能因为没加锁丢条
            var journal = new ActivityJournal(1000);
            const int perThread = 200;

            Parallel.For(0, 4, t =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    journal.Record(Make("completed", (t * perThread) + i));
                }
            });

            Assert.Equal(4 * perThread, journal.Count);
            Assert.Equal(4 * perThread, journal.Recent(1000).Count);

            // 每条网址只出现一次（没有写坏的重复）
            Assert.Equal(4 * perThread, journal.Recent(1000).Select(a => a.Url).Distinct().Count());
        }

        [Fact]
        public void Recent_SurvivesRingWrapUnderConcurrency()
        {
            // 容量小于写入量时环形会绕回去；并发下读到的必须是"最近写进来的那批"，
            // 不能是错位拼接出来的（错位会读到已经该淘汰的老条目）
            var journal = new ActivityJournal(50);
            const int perThread = 100;

            Parallel.For(0, 4, t =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    journal.Record(Make("completed", (t * perThread) + i));
                }
            });

            var got = journal.Recent(50);

            Assert.Equal(50, got.Count);
            Assert.Equal(50, got.Select(a => a.Url).Distinct().Count());

            // 最新一条紧跟下一次写入：绕回之后指针仍然指着"下一个要写的槽"
            journal.Record(Make("completed", 9999));
            Assert.Equal("http://example.test/9999", journal.Recent(1)[0].Url);
            Assert.Equal(50, journal.Count);
        }
    }
}
