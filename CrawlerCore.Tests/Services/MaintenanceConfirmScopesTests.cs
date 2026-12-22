// <copyright file="MaintenanceConfirmScopesTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// <see cref="MaintenanceConfirmScopes"/>：令牌绑定的范围必须"改一点就不同".
/// </summary>
/// <remarks>
/// <para>要防的具体逃逸：拿一张 <c>days=30&amp;max=5000</c> 的令牌去执行 <c>days=3650&amp;max=0</c>（不限）。
/// 如果 scope 只写 target，两次完全一样，令牌就能授权任意规模的删除。</para>
/// <para>还要防"同一件事写成两个 scope"：<c>max=0</c> 与 <c>max=-1</c> 都表示不限，
/// 归一成 <c>all</c>，否则同一份参数换个写法就得重新换令牌。</para>
/// </remarks>
public sealed class MaintenanceConfirmScopesTests
{
    /// <summary>
    /// RawData 清理的 scope 带上天数与条数.
    /// </summary>
    [Fact]
    public void RawDataCleanup_EncodesDaysAndMax()
    {
        Assert.Equal("raw-data:cleanup:days=30:max=5000", MaintenanceConfirmScopes.RawDataCleanup(30, 5000));
    }

    /// <summary>
    /// 天数小于 1 按 30 天（与端点口径一致），不能变成两个不同的 scope.
    /// </summary>
    [Fact]
    public void RawDataCleanup_NormalizesNonPositiveDays()
    {
        Assert.Equal(
            MaintenanceConfirmScopes.RawDataCleanup(30, 100),
            MaintenanceConfirmScopes.RawDataCleanup(0, 100));
        Assert.Equal(
            MaintenanceConfirmScopes.RawDataCleanup(30, 100),
            MaintenanceConfirmScopes.RawDataCleanup(-7, 100));
    }

    /// <summary>
    /// 条数小于等于 0 都表示不限，统一写成 all.
    /// </summary>
    [Fact]
    public void RawDataCleanup_NormalizesUnlimitedMax()
    {
        Assert.Equal("raw-data:cleanup:days=30:max=all", MaintenanceConfirmScopes.RawDataCleanup(30, 0));
        Assert.Equal(
            MaintenanceConfirmScopes.RawDataCleanup(30, 0),
            MaintenanceConfirmScopes.RawDataCleanup(30, -1));
    }

    /// <summary>
    /// 改天数或改条数必须得到不同 scope：这就是"令牌不能授权更大范围"的那道闸.
    /// </summary>
    [Fact]
    public void RawDataCleanup_DifferentScaleYieldsDifferentScope()
    {
        var baseline = MaintenanceConfirmScopes.RawDataCleanup(30, 5000);

        Assert.NotEqual(baseline, MaintenanceConfirmScopes.RawDataCleanup(3650, 5000));
        Assert.NotEqual(baseline, MaintenanceConfirmScopes.RawDataCleanup(30, 500));
        Assert.NotEqual(baseline, MaintenanceConfirmScopes.RawDataCleanup(30, 0));
    }

    /// <summary>
    /// 三个入口就算参数一模一样也不能互相顶用：前缀不同.
    /// </summary>
    [Fact]
    public void DifferentEndpointsNeverShareAScope()
    {
        Assert.NotEqual(
            MaintenanceConfirmScopes.RawDataCleanup(30, 5000),
            MaintenanceConfirmScopes.ApiIndexPrune(30, 5000));
        Assert.NotEqual(
            MaintenanceConfirmScopes.RawDataCleanup(30, 5000),
            MaintenanceConfirmScopes.MaintenanceCleanup("all", 30, 5000, allowEmptyReferenceSet: false));
    }

    /// <summary>
    /// 合并入口：target 与 allowEmpty 都要进 scope，换 target 需重新换令牌.
    /// </summary>
    [Fact]
    public void MaintenanceCleanup_EncodesTargetAndAllowFlag()
    {
        Assert.Equal(
            "maintenance:cleanup:blobs:days=30:max=5000:allowEmpty=true",
            MaintenanceConfirmScopes.MaintenanceCleanup("blobs", 30, 5000, allowEmptyReferenceSet: true));

        Assert.NotEqual(
            MaintenanceConfirmScopes.MaintenanceCleanup("blobs", 30, 5000, allowEmptyReferenceSet: true),
            MaintenanceConfirmScopes.MaintenanceCleanup("rawdata", 30, 5000, allowEmptyReferenceSet: true));

        Assert.NotEqual(
            MaintenanceConfirmScopes.MaintenanceCleanup("blobs", 30, 5000, allowEmptyReferenceSet: true),
            MaintenanceConfirmScopes.MaintenanceCleanup("blobs", 30, 5000, allowEmptyReferenceSet: false));
    }
}
