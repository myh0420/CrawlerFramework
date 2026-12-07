// CrawlerCore/Extractors/FileSelectorFingerprintStore.cs

namespace CrawlerFramework.CrawlerCore.Extractors;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerEntity.Models;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

/// <summary>
/// 文件版的元素指纹存储：整份 JSON 读入内存，写入走临时文件替换.
/// </summary>
/// <remarks>
/// 指纹量级是"站点数 × 字段数"，几千条封顶，不值得为它引入数据库依赖；
/// 和接口索引一样用 <c>.tmp</c> + <c>File.Move</c> 保证中途崩溃不会留下半份文件。
/// </remarks>
public sealed class FileSelectorFingerprintStore : ISelectorFingerprintStore
{
    private readonly string path;

    private readonly int maxEntries;

    private readonly ILogger<FileSelectorFingerprintStore> logger;

    private readonly SemaphoreSlim gate = new(1, 1);

    private Dictionary<string, SelectorFingerprint>? entries;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSelectorFingerprintStore"/> class.
    /// </summary>
    /// <param name="path">指纹文件路径；相对路径按程序目录解析.</param>
    /// <param name="maxEntries">最多保留条数；小于等于 0 表示不限.</param>
    /// <param name="logger">日志记录器.</param>
    public FileSelectorFingerprintStore(string path, int maxEntries, ILogger<FileSelectorFingerprintStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        this.path = Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
        this.maxEntries = maxEntries;
        this.logger = logger;
    }

    /// <inheritdoc/>
    public async Task<SelectorFingerprint?> GetAsync(string host, string rule, CancellationToken cancellationToken = default)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await this.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            return this.entries!.TryGetValue(BuildKey(host, rule), out var fingerprint) ? fingerprint : null;
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task SaveAsync(SelectorFingerprint fingerprint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);

        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await this.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

            fingerprint.UpdatedAt = DateTime.UtcNow;
            this.entries![BuildKey(fingerprint.Host, fingerprint.Rule)] = fingerprint;

            if (this.maxEntries > 0 && this.entries.Count > this.maxEntries)
            {
                // 淘汰最久没更新的，避免长期换站点后文件无限长
                foreach (var key in this.entries
                             .OrderBy(pair => pair.Value.UpdatedAt)
                             .Take(this.entries.Count - this.maxEntries)
                             .Select(pair => pair.Key)
                             .ToList())
                {
                    this.entries.Remove(key);
                }
            }

            await this.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    private static string BuildKey(string host, string rule) => (host ?? string.Empty).ToLowerInvariant() + "\u001f" + rule;

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (this.entries != null)
        {
            return;
        }

        var loaded = new Dictionary<string, SelectorFingerprint>(StringComparer.Ordinal);
        if (File.Exists(this.path))
        {
            try
            {
                var json = await File.ReadAllTextAsync(this.path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                var list = JsonConvert.DeserializeObject<List<SelectorFingerprint>>(json) ?? [];
                foreach (var item in list)
                {
                    if (!string.IsNullOrWhiteSpace(item.Rule))
                    {
                        loaded[BuildKey(item.Host, item.Rule)] = item;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // 指纹只是加速用的缓存，坏了就当没有，不要让它拖垮解析
                this.logger?.LogWarning(ex, "读取元素指纹失败，按空索引继续：{Path}", this.path);
                loaded.Clear();
            }
        }

        this.entries = loaded;
    }

    private async Task FlushAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(this.path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var payload = JsonConvert.SerializeObject(this.entries!.Values.OrderBy(item => item.Host).ThenBy(item => item.Rule), Formatting.Indented);
        var tempPath = this.path + ".tmp";
        await File.WriteAllTextAsync(tempPath, payload, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, this.path, true);
    }
}