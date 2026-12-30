// <copyright file="ConfigWritePathTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using System.Text.Json;
using System.Text.Json.Nodes;
using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 配置写回文件的闭环：<c>POST /api/config</c> / <c>reset</c> 走的就是 <see cref="JsonConfigService.SaveConfigAsync"/>.
/// </summary>
/// <remarks>
/// <para>修前这里是 <c>Serialize(new { CrawlerConfig, Logging, AllowedHosts })</c> 整份覆盖：
/// appsettings.json 里的 <c>Monitor</c>（<c>ApiToken</c>，写接口令牌）和 <c>Logging:File</c>（滚动日志）
/// 都不在模型里，一次"保存配置"就被抹掉——令牌没了等于鉴权静默关闭，日志段没了等于文件日志静默关闭。</para>
/// <para>现在改成"读旧文件 → 只合并我们建模的键 → 先写 .tmp 再改名"，这批用例把三件事钉住：
/// 其它段留着、写出去的东西读得回来、读不懂的文件不覆盖。</para>
/// </remarks>
public sealed class ConfigWritePathTests
{
    private const string ExistingFile = """
        {
          "Logging": {
            "LogLevel": { "Default": "Warning" },
            "File": { "Enabled": true, "Directory": "D:\\Work\\logs", "RetentionFiles": 3 }
          },
          "Monitor": { "ApiToken": "secret-token" },
          "crawlerConfig": {
            "Basic": { "maxConcurrentTasks": 2 },
            "Storage": { "type": "FileSystem", "fileSystemPath": "D:\\Work\\data" }
          },
          "Kestrel": { "Limits": { "MaxRequestBodySize": 1000 } }
        }
        """;

    /// <summary>
    /// 保存配置只能动我们建模的那几个键：令牌、滚动日志、其它第三方段一个都不能丢.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_KeepsOtherSections()
    {
        await WithTempConfigAsync(ExistingFile, async (service, path) =>
        {
            var config = new AppCrawlerConfig();
            config.CrawlerConfig.Basic.MaxConcurrentTasks = 9;

            await service.SaveConfigAsync(config);

            var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            Assert.Equal("secret-token", root["Monitor"]!["ApiToken"]!.GetValue<string>());
            Assert.True(root["Logging"]!["File"]!["Enabled"]!.GetValue<bool>());
            Assert.Equal("D:\\Work\\logs", root["Logging"]!["File"]!["Directory"]!.GetValue<string>());
            Assert.Equal(3, root["Logging"]!["File"]!["RetentionFiles"]!.GetValue<int>());
            Assert.Equal(1000, root["Kestrel"]!["Limits"]!["MaxRequestBodySize"]!.GetValue<int>());
            Assert.Equal(9, root["crawlerConfig"]!["Basic"]!["maxConcurrentTasks"]!.GetValue<int>());
        });
    }

    /// <summary>
    /// <c>Logging</c> 只建模了 <c>LogLevel</c>，写 LogLevel 不能把 <c>File</c> 顺手删掉.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_KeepsLoggingFileSection()
    {
        await WithTempConfigAsync(ExistingFile, async (service, path) =>
        {
            await service.SaveConfigAsync(new AppCrawlerConfig());

            var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            Assert.NotNull(root["Logging"]!["File"]);
            Assert.NotNull(root["Logging"]!["LogLevel"]);
        });
    }

    /// <summary>
    /// "重置为默认值"也不能把令牌抹掉——那是安全配置，不是爬虫参数.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_ResetToDefaults_KeepsApiToken()
    {
        await WithTempConfigAsync(ExistingFile, async (service, path) =>
        {
            await service.SaveConfigAsync(new AppCrawlerConfig());

            var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            Assert.Equal("secret-token", root["Monitor"]!["ApiToken"]!.GetValue<string>());
        });
    }

    /// <summary>
    /// 写出去的文件里不能有 null：那是下一轮启动要处理的东西（15.38）.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_WritesNoNulls()
    {
        await WithTempConfigAsync(ExistingFile, async (service, path) =>
        {
            var config = new AppCrawlerConfig();
            config.CrawlerConfig.Proxy.ProxyUrls = null!;

            await service.SaveConfigAsync(config);

            JsonNullTolerance.StripNulls(await File.ReadAllTextAsync(path), out var removed);
            Assert.Empty(removed);
        });
    }

    /// <summary>
    /// 写回之后必须能原样读回来（同一份服务、同一条路径）.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_RoundTrips()
    {
        await WithTempConfigAsync(ExistingFile, async (service, path) =>
        {
            var config = new AppCrawlerConfig();
            config.CrawlerConfig.Storage.ApiIndexRetention.Enabled = true;
            config.CrawlerConfig.Storage.ApiIndexRetention.RetentionDays = 11;

            await service.SaveConfigAsync(config);
            var reloaded = await service.LoadConfigAsync();

            Assert.True(reloaded.CrawlerConfig.Storage.ApiIndexRetention.Enabled);
            Assert.Equal(11, reloaded.CrawlerConfig.Storage.ApiIndexRetention.RetentionDays);
            Assert.True(File.Exists(path));
        });
    }

    /// <summary>
    /// 先写 .tmp 再改名：成功了不留临时文件.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_LeavesNoTempFile()
    {
        await WithTempConfigAsync(ExistingFile, async (service, path) =>
        {
            await service.SaveConfigAsync(new AppCrawlerConfig());

            Assert.False(File.Exists(path + ".tmp"), "临时文件必须已经改名，不能留在目录里");
        });
    }

    /// <summary>
    /// 旧文件不是合法 JSON（手改写错了）时：原文原样备份一份，再按当前配置整份写入.
    /// </summary>
    /// <returns>任务.</returns>
    /// <remarks>
    /// <para>这条口径在 111 项改过。原来是"抛错、一个字节都不动"，理由是"覆盖一份看不懂的配置等于替用户删东西"。
    /// 实测发现它会把用户锁死在死路上：文件坏着的时候既重载不进来（保留旧配置），也保存不出去（每次都 500），
    /// 页面上任何操作都救不回来，只能自己去文本编辑器里找那个逗号。</para>
    /// <para>现在改成"备份原文 → 整份写入"：原文件一个字节都没丢（备份里是原样那份），
    /// 用户还能用页面把配置写回去。</para>
    /// </remarks>
    [Fact]
    public async Task SaveConfigAsync_BrokenFile_BacksUpOriginalThenWrites()
    {
        const string Broken = "{ this is not json";
        await WithTempConfigAsync(Broken, async (service, path) =>
        {
            await service.SaveConfigAsync(new AppCrawlerConfig());

            Assert.NotNull(service.LastBrokenBackupPath);
            Assert.Equal(Broken, await File.ReadAllTextAsync(service.LastBrokenBackupPath!));

            // 写回去的必须是一份能读的配置（否则下一次启动又要走"退回默认"）
            var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            Assert.True(root.ContainsKey("crawlerConfig"));
        });
    }

    /// <summary>
    /// 根是数组这类"结构不对"的文件仍然拒绝覆盖：那是看不懂结构，不是手滑写错一个字符.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_RootIsArray_StillRefuses()
    {
        const string ArrayRoot = "[1, 2, 3]";
        await WithTempConfigAsync(ArrayRoot, async (service, path) =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveConfigAsync(new AppCrawlerConfig()));

            Assert.Equal(ArrayRoot, await File.ReadAllTextAsync(path));
        });
    }

    /// <summary>
    /// 文件不存在时照常创建（首次保存不该报错）.
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_CreatesMissingFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"crawler-write-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");

        try
        {
            var service = new JsonConfigService(null, null, null, path);
            var config = new AppCrawlerConfig();
            config.CrawlerConfig.Basic.MaxConcurrentTasks = 3;

            await service.SaveConfigAsync(config);

            var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            Assert.Equal(3, root["crawlerConfig"]!["Basic"]!["maxConcurrentTasks"]!.GetValue<int>());
            Assert.True(root.ContainsKey("allowedHosts"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>
    /// 键名大小写不能写出"两份"：样例 appsettings 的 crawlerConfig 内层是 PascalCase，
    /// 序列化出来是 camelCase，按字面合并会出现 <c>Downloads</c> + <c>downloads</c>，
    /// 严格 JSON 解析器直接拒绝。
    /// </summary>
    /// <returns>任务.</returns>
    [Fact]
    public async Task SaveConfigAsync_DoesNotDuplicateKeysByCasing()
    {
        const string PascalInside = """
            {
              "crawlerConfig": {
                "Basic": { "MaxConcurrentTasks": 2 },
                "Downloads": { "Timeout": 30 },
                "Storage": { "Type": "FileSystem" }
              }
            }
            """;

        await WithTempConfigAsync(PascalInside, async (service, path) =>
        {
            var config = new AppCrawlerConfig();
            config.CrawlerConfig.Basic.MaxConcurrentTasks = 9;

            await service.SaveConfigAsync(config);

            var text = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("\"downloads\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\"basic\"", text, StringComparison.Ordinal);

            var root = JsonNode.Parse(text)!.AsObject();
            var keys = root["crawlerConfig"]!.AsObject().Select(p => p.Key).ToList();
            Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(9, root["crawlerConfig"]!["Basic"]!["MaxConcurrentTasks"]!.GetValue<int>());
            Assert.Equal(30, root["crawlerConfig"]!["Downloads"]!["Timeout"]!.GetValue<int>());
        });
    }

    private static async Task WithTempConfigAsync(string initialJson, Func<JsonConfigService, string, Task> body)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"crawler-write-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");
        await File.WriteAllTextAsync(path, initialJson);

        try
        {
            var service = new JsonConfigService(null, null, null, path);
            await body(service, path);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
