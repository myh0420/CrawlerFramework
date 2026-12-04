// CrawlerScheduler/UrlStateSnapshotStore.cs
using System.Text.Json;

namespace CrawlerFramework.CrawlerScheduler;

/// <summary>
/// 调度器 URL 状态的落盘快照，用于重启后跳过已处理过的 URL。
/// </summary>
/// <remarks>
/// 只保存已完成与最终失败的条目：排队中与执行中的 URL 没有保留价值，
/// 重启后由种子地址或链接发现重新入队即可。
/// </remarks>
internal sealed class UrlStateSnapshotStore
{
    /// <summary>
    /// 快照文件格式版本，升级格式时用于识别旧文件。
    /// </summary>
    private const int CurrentVersion = 1;

    /// <summary>
    /// 快照文件路径。
    /// </summary>
    private readonly string filePath;

    /// <summary>
    /// 初始化 <see cref="UrlStateSnapshotStore"/> 类的新实例。
    /// </summary>
    /// <param name="filePath">快照文件路径。</param>
    public UrlStateSnapshotStore(string filePath)
    {
        this.filePath = filePath;
    }

    /// <summary>
    /// 读取快照，文件不存在或损坏时返回空集合。
    /// </summary>
    /// <returns>URL 与其状态值的映射。</returns>
    public async Task<List<SnapshotEntry>> LoadAsync()
    {
        if (!File.Exists(this.filePath))
        {
            return [];
        }

        try
        {
            await using var stream = File.OpenRead(this.filePath);
            var snapshot = await JsonSerializer.DeserializeAsync<SnapshotFile>(stream);

            if (snapshot == null || snapshot.Version != CurrentVersion || snapshot.Entries == null)
            {
                return [];
            }

            return snapshot.Entries;
        }
        catch (Exception)
        {
            // 快照只是加速手段，损坏时按"没有历史"处理即可，不能因此启动失败
            return [];
        }
    }

    /// <summary>
    /// 原子写入快照：先写临时文件再替换，避免进程中断留下半个文件。
    /// </summary>
    /// <param name="entries">要保存的条目。</param>
    /// <returns>写入完成的任务。</returns>
    public async Task SaveAsync(List<SnapshotEntry> entries)
    {
        var directory = Path.GetDirectoryName(this.filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var snapshot = new SnapshotFile
        {
            Version = CurrentVersion,
            Entries = entries,
        };

        var tempPath = this.filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, snapshot);
        }

        File.Move(tempPath, this.filePath, overwrite: true);
    }

    /// <summary>
    /// 单条快照记录。
    /// </summary>
    internal sealed class SnapshotEntry
    {
        /// <summary>
        /// Gets or sets 标准化后的 URL。
        /// </summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets 状态值，对应调度器 UrlState 枚举的整型值（2=Done，3=Failed）。
        /// </summary>
        public int State { get; set; }
    }

    /// <summary>
    /// 快照文件根对象。
    /// </summary>
    private sealed class SnapshotFile
    {
        /// <summary>
        /// Gets or sets 文件格式版本。
        /// </summary>
        public int Version { get; set; }

        /// <summary>
        /// Gets or sets 条目集合。
        /// </summary>
        public List<SnapshotEntry>? Entries { get; set; }
    }
}