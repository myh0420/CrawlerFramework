// <copyright file="JsonNullToleranceTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using System.Text.Json;
using CrawlerFramework.CrawlerCore.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

/// <summary>
/// JSON 配置里 <c>null</c> 值的容错（<see cref="JsonConfigService"/> 那条不走 binder 的路径）.
/// </summary>
/// <remarks>
/// 钉住的事实：<c>"maxEntries": null</c> 会让 <c>System.Text.Json</c> 抛 <c>JsonException</c>，
/// 而 <see cref="JsonConfigService.LoadConfigAsync"/> 的 catch 会把它当成"整份文件坏了"退回默认配置——
/// 服务照常起来，但用户写的所有值一起消失。修法是读之前把 null 属性摘掉（<see cref="JsonNullTolerance"/>），
/// 与 15.37 的 binder 路径同一套口径：null = 未配置，非法值仍然报错。
/// </remarks>
public sealed class JsonNullToleranceTests
{
    private const string NullMaxEntries = """
        {
          "crawlerConfig": {
            "storage": {
              "type": "Database",
              "apiIndexRetention": { "enabled": true, "maxEntries": null, "retentionDays": 7 }
            }
          }
        }
        """;

    /// <summary>
    /// 摘掉 null 属性，同级值是特意写的就一个都不能动.
    /// </summary>
    [Fact]
    public void StripNulls_RemovesOnlyNulls()
    {
        var json = """
            {
              "keepZero": 0,
              "keepFalse": false,
              "keepEmpty": "",
              "dropMe": null,
              "nested": { "dropMeToo": null, "stay": "x" }
            }
            """;

        var stripped = JsonNullTolerance.StripNulls(json, out var removed);

        using var doc = JsonDocument.Parse(stripped);
        var root = doc.RootElement;
        Assert.Equal(0, root.GetProperty("keepZero").GetInt32());
        Assert.False(root.GetProperty("keepFalse").GetBoolean());
        Assert.Equal(string.Empty, root.GetProperty("keepEmpty").GetString());
        Assert.False(root.TryGetProperty("dropMe", out _));
        Assert.False(root.GetProperty("nested").TryGetProperty("dropMeToo", out _));
        Assert.Equal("x", root.GetProperty("nested").GetProperty("stay").GetString());
        Assert.Equal(2, removed.Count);
    }

    /// <summary>
    /// 被摘掉的键要报出完整路径，否则日志里只写"有一个 null"等于没说.
    /// </summary>
    [Fact]
    public void StripNulls_ReportsFullPath()
    {
        JsonNullTolerance.StripNulls(NullMaxEntries, out var removed);

        Assert.Contains("$.crawlerConfig.storage.apiIndexRetention.maxEntries", removed);
    }

    /// <summary>
    /// 没有 null 时原样返回：不重新序列化，避免顺手改掉缩进、注释之外的东西.
    /// </summary>
    [Fact]
    public void StripNulls_NoNulls_ReturnsInputAsIs()
    {
        var json = """{ "a": 1 }""";

        var stripped = JsonNullTolerance.StripNulls(json, out var removed);

        Assert.Same(json, stripped);
        Assert.Empty(removed);
    }

    /// <summary>
    /// 数组里的 null 元素刻意不动：摘元素会悄悄改下标语义.
    /// </summary>
    [Fact]
    public void StripNulls_LeavesArrayElementsAlone()
    {
        var json = """{ "list": [null, "x"] }""";

        var stripped = JsonNullTolerance.StripNulls(json, out var removed);

        using var doc = JsonDocument.Parse(stripped);
        Assert.Equal(2, doc.RootElement.GetProperty("list").GetArrayLength());
        Assert.Empty(removed);
    }

    /// <summary>
    /// 文件本身不是合法 JSON 时不装作能修——交给调用方按"文件坏了"处理.
    /// </summary>
    [Fact]
    public void StripNulls_InvalidJson_Throws()
    {
        // 具体是 JsonReaderException（JsonException 的子类），断言基类即可
        Assert.ThrowsAny<JsonException>(() => JsonNullTolerance.StripNulls("{ not json", out _));
    }

    /// <summary>
    /// 走完整的 LoadConfigAsync：null 不该让整份配置退回默认，其它值必须留着.
    /// </summary>
    [Fact]
    public async Task LoadConfigAsync_NullValue_KeepsEverythingElse()
    {
        await WithConfigFileAsync(NullMaxEntries, async (service, logger) =>
        {
            var config = await service.LoadConfigAsync();

            Assert.Equal("Database", config.CrawlerConfig.Storage.Type);
            Assert.True(config.CrawlerConfig.Storage.ApiIndexRetention.Enabled);
            Assert.Equal(7, config.CrawlerConfig.Storage.ApiIndexRetention.RetentionDays);
            Assert.Equal(100_000, config.CrawlerConfig.Storage.ApiIndexRetention.MaxEntries);

            // 曾经这里是一条 "Failed to load config" + 全默认值
            logger.Verify(
                x => x.Log(
                    LogLevel.Warning,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("maxEntries", StringComparison.Ordinal)),
                    It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
            logger.Verify(
                x => x.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Never);
        });
    }

    /// <summary>
    /// 整个节写成 null 时，属性初始化器接管：拿到的是默认实例，不是 null 引用.
    /// </summary>
    [Fact]
    public async Task LoadConfigAsync_NullSection_FallsBackToDefaultInstance()
    {
        const string Json = """{ "crawlerConfig": { "storage": null } }""";

        await WithConfigFileAsync(Json, async (service, _) =>
        {
            var config = await service.LoadConfigAsync();

            Assert.NotNull(config.CrawlerConfig.Storage);
            Assert.Equal("FileSystem", config.CrawlerConfig.Storage.Type);
            Assert.NotNull(config.CrawlerConfig.Storage.ApiIndexRetention);
        });
    }

    /// <summary>
    /// 非空非法值仍然是"文件有问题"：这是刻意保留的行为，不在容错范围里.
    /// </summary>
    [Fact]
    public async Task LoadConfigAsync_InvalidValue_StillFallsBackToDefaults()
    {
        const string Json = """
            {
              "crawlerConfig": {
                "storage": { "type": "Database", "apiIndexRetention": { "maxEntries": "abc" } }
              }
            }
            """;

        await WithConfigFileAsync(Json, async (service, _) =>
        {
            var config = await service.LoadConfigAsync();

            // 退回默认配置的标志：用户写的 Database 也没了
            Assert.Equal("FileSystem", config.CrawlerConfig.Storage.Type);
            Assert.Equal(100_000, config.CrawlerConfig.Storage.ApiIndexRetention.MaxEntries);
        });
    }

    private static async Task WithConfigFileAsync(string json, Func<JsonConfigService, Mock<ILogger<JsonConfigService>>, Task> body)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"crawler-jsonnull-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "appsettings.json");
        await File.WriteAllTextAsync(path, json);

        try
        {
            var logger = new Mock<ILogger<JsonConfigService>>();
            var service = new JsonConfigService(logger.Object, null, null, path);
            await body(service, logger);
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
