// <copyright file="ApiIndexRetentionDefaultsTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// 接口索引条数上限的后端相关默认值测试.
/// </summary>
public class ApiIndexRetentionDefaultsTests
{
    /// <summary>
    /// 文件后端未显式配置时，按 5 万收敛（整份索引常驻内存）.
    /// </summary>
    [Fact]
    public void ResolveMaxEntries_FileBackendNotConfigured_UsesFileSystemDefault()
    {
        var effective = ApiIndexRetentionDefaults.ResolveMaxEntries(
            new ApiIndexRetentionConfig().MaxEntries,
            explicitlyConfigured: false,
            fileSystemBackend: true);

        Assert.Equal(ApiIndexRetentionDefaults.FileSystemMaxEntries, effective);
        Assert.Equal(50_000, effective);
    }

    /// <summary>
    /// SQL 后端未显式配置时仍是 10 万：条目在表里，内存不随条数线性增长.
    /// </summary>
    [Fact]
    public void ResolveMaxEntries_DatabaseNotConfigured_KeepsDatabaseDefault()
    {
        var effective = ApiIndexRetentionDefaults.ResolveMaxEntries(
            new ApiIndexRetentionConfig().MaxEntries,
            explicitlyConfigured: false,
            fileSystemBackend: false);

        Assert.Equal(ApiIndexRetentionDefaults.DatabaseMaxEntries, effective);
        Assert.Equal(100_000, effective);
    }

    /// <summary>
    /// 用户显式写下的数字永远照用，哪怕文件后端更大：调参不能被悄悄改掉.
    /// </summary>
    /// <param name="configured">配置值.</param>
    [Theory]
    [InlineData(200_000)]
    [InlineData(10_000)]
    public void ResolveMaxEntries_ExplicitlyConfigured_IsHonored(int configured)
    {
        var effective = ApiIndexRetentionDefaults.ResolveMaxEntries(
            configured,
            explicitlyConfigured: true,
            fileSystemBackend: true);

        Assert.Equal(configured, effective);
    }

    /// <summary>
    /// 小于等于 0 表示不限，不能被默认值覆盖成 5 万.
    /// </summary>
    [Fact]
    public void ResolveMaxEntries_ZeroMeansUnlimited_WhenExplicit()
    {
        var effective = ApiIndexRetentionDefaults.ResolveMaxEntries(
            0,
            explicitlyConfigured: true,
            fileSystemBackend: true);

        Assert.Equal(0, effective);
    }
}