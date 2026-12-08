// <copyright file="BlobGcCommand.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerConsole
{
    using CrawlerFramework.CrawlerCore.Services;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using CrawlerFramework.CrawlerEntity.Storage;
    using CrawlerFramework.CrawlerInterFaces.Interfaces;
    using CrawlerFramework.CrawlerStorage;
    using Microsoft.Extensions.Logging.Abstractions;

    /// <summary>
    /// <c>blob-gc</c> 子命令：把存储记录已不再引用的内容块从磁盘清掉.
    /// </summary>
    internal static class BlobGcCommand
    {
        /// <summary>
        /// 执行子命令.
        /// </summary>
        /// <param name="args">完整命令行参数，args[0] 为 blob-gc.</param>
        /// <returns>进程退出码：0 成功，2 参数或执行错误.</returns>
        public static async Task<int> RunAsync(string[] args)
        {
            var dryRun = false;
            var force = false;
            string? storageOverride = null;
            string? blobDirectory = null;

            for (var i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--dry-run":
                        dryRun = true;
                        break;
                    case "--force":
                        force = true;
                        break;
                    case "--storage":
                        storageOverride = TakeValue(args, ref i, "--storage");
                        break;
                    case "--blob-dir":
                        blobDirectory = TakeValue(args, ref i, "--blob-dir");
                        break;
                    case "-h":
                    case "--help":
                        PrintUsage();
                        return 0;
                    default:
                        Console.Error.WriteLine($"未知参数：{args[i]}");
                        PrintUsage();
                        return 2;
                }
            }

            var storageType = storageOverride
                ?? Environment.GetEnvironmentVariable("CRAWLER_STORAGE")
                ?? "FileSystem";

            IStorageProvider storage;
            try
            {
                storage = CreateStorage(storageType);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"创建存储失败（{storageType}）：{ex.Message}");
                return 2;
            }

            var blobStore = new ContentBlobStore(blobDirectory);
            Console.WriteLine($"[blob-gc] 存储后端：{storageType}");
            Console.WriteLine($"[blob-gc] blobs 目录：{blobStore.RootDirectory}");
            Console.WriteLine($"[blob-gc] 模式：{(dryRun ? "试运行（不删除）" : force ? "执行删除（--force）" : "执行删除")}");

            try
            {
                await storage.InitializeAsync();
                var collector = new BlobGarbageCollector(
                    storage,
                    blobStore,
                    NullLogger<BlobGarbageCollector>.Instance);

                var result = await collector.CollectAsync(dryRun, allowEmptyReferenceSet: force);

                Console.WriteLine();
                Console.WriteLine($"内容块总数        : {result.TotalBlobs}");
                Console.WriteLine($"引用集扫描        : {(result.RecordsScanned < 0 ? "后端不报告" : result.RecordsScanned.ToString())} 条（读失败 {result.RecordsUnreadable}）");
                Console.WriteLine($"仍被记录引用      : {result.ReferencedBlobs}");
                Console.WriteLine($"判定为孤儿        : {result.OrphanBlobs}");
                Console.WriteLine($"已删除            : {result.DeletedBlobs}");
                Console.WriteLine($"释放空间(字节)    : {result.DeletedBytes}");
                Console.WriteLine($"删除失败          : {result.Errors.Count}");

                foreach (var error in result.Errors.Take(20))
                {
                    Console.WriteLine($"  ! {error}");
                }

                if (dryRun && result.OrphanBlobs > 0)
                {
                    Console.WriteLine();
                    Console.WriteLine("以上为试运行结果，去掉 --dry-run 才会真正删除。");
                }

                return result.Errors.Count == 0 ? 0 : 1;
            }
            catch (InvalidOperationException ex)
            {
                Console.Error.WriteLine($"[blob-gc] 已中止：{ex.Message}");
                return 2;
            }
            finally
            {
                if (storage is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync();
                }
                else if (storage is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }

        private static string TakeValue(string[] args, ref int index, string name)
        {
            if (index + 1 >= args.Length)
            {
                throw new ArgumentException($"参数 {name} 缺少取值");
            }

            return args[++index];
        }

        private static IStorageProvider CreateStorage(string storageType)
        {
            if (string.Equals(storageType, "SQLite", StringComparison.OrdinalIgnoreCase))
            {
                return new SQLiteStorage(
                    Environment.GetEnvironmentVariable("CRAWLER_SQLITE_PATH") ?? CrawlerDefaults.SqliteDatabasePath,
                    null);
            }

            if (string.Equals(storageType, "MySQL", StringComparison.OrdinalIgnoreCase))
            {
                var conn = Environment.GetEnvironmentVariable("CRAWLER_MYSQL_CONN")
                    ?? throw new ArgumentException("CRAWLER_STORAGE=MySQL 需要 CRAWLER_MYSQL_CONN");
                return new MySQLStorage(conn, null);
            }

            if (string.Equals(storageType, "MongoDB", StringComparison.OrdinalIgnoreCase))
            {
                return new MongoDBStorage(
                    Environment.GetEnvironmentVariable("CRAWLER_MONGO_URL") ?? "mongodb://localhost:27017",
                    null);
            }

            if (string.Equals(storageType, "FileSystem", StringComparison.OrdinalIgnoreCase))
            {
                return new FileSystemStorage(
                    Environment.GetEnvironmentVariable("CRAWLER_FS_PATH") ?? CrawlerDefaults.FileSystemDirectory,
                    null);
            }

            throw new ArgumentException($"未知存储后端：{storageType}（支持 FileSystem/SQLite/MySQL/MongoDB）");
        }

        private static void PrintUsage()
        {
            Console.WriteLine("用法：CrawlerConsole blob-gc [选项]");
            Console.WriteLine();
            Console.WriteLine("把存储记录已不再引用的内容块（blobs/<hash>/<hash>.ext）从磁盘删除。");
            Console.WriteLine("只应在本进程没有爬取任务时执行。");
            Console.WriteLine();
            Console.WriteLine("选项：");
            Console.WriteLine("  --dry-run            只统计不删除");
            Console.WriteLine("  --force              引用集不可信时也执行删除（为空或有记录读不出来）；这是最后一道保险");
            Console.WriteLine("  --storage <name>     覆盖 CRAWLER_STORAGE：FileSystem/SQLite/MySQL/MongoDB");
            Console.WriteLine("  --blob-dir <path>    覆盖 blobs 根目录（默认 <数据目录>/blobs）");
            Console.WriteLine("  -h, --help           显示本帮助");
        }
    }
}