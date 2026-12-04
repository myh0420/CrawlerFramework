// CrawlerEntity/Configuration/CrawlerDefaults.cs
namespace CrawlerFramework.CrawlerEntity.Configuration
{
    /// <summary>
    /// 框架级默认路径。
    /// 运行时数据不再默认落在当前工作目录，避免在仓库目录里跑一次就多出一堆状态文件被提交。
    /// </summary>
    public static class CrawlerDefaults
    {
        /// <summary>
        /// 覆盖默认数据目录的环境变量。
        /// </summary>
        public const string DataDirectoryEnvironmentVariable = "CRAWLER_DATA_DIR";

        /// <summary>
        /// 默认数据目录：优先取环境变量，其次用户本地应用数据目录，最后退回程序目录。
        /// </summary>
        public static string DataDirectory => ResolveDataDirectory();

        /// <summary>
        /// 默认 SQLite 数据库文件（位于数据目录下）。
        /// </summary>
        public static string SqliteDatabasePath => Path.Combine(DataDirectory, "crawler_data.db");

        /// <summary>
        /// 默认文件系统存储目录（位于数据目录下）。
        /// </summary>
        public static string FileSystemDirectory => Path.Combine(DataDirectory, "crawler_data");

        private static string ResolveDataDirectory()
        {
            var configured = Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return Path.GetFullPath(configured);
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "CrawlerFramework");
            }

            return Path.Combine(AppContext.BaseDirectory, "crawler_data");
        }
    }
}