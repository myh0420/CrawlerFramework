// <copyright file="ReferenceScanReportingTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using CrawlerFramework.CrawlerCore.Services;
using Xunit;

/// <summary>
/// <see cref="ReferenceScanReporting"/>：<c>-1</c> 必须被解释成"后端不报告"，而不是"扫了 0 条".
/// </summary>
/// <remarks>
/// 这个数字就排在 <c>referenceSetComplete</c> 旁边，而后者决定"要不要拒绝删除孤儿块"。
/// 把 <c>-1</c> 读成"一条都没扫到"，正好会把人推向"库是空的、可以删干净"的错误结论。
/// </remarks>
public sealed class ReferenceScanReportingTests
{
    /// <summary>
    /// <c>-1</c> 视为不报告.
    /// </summary>
    [Fact]
    public void Negative_IsNotReported()
    {
        Assert.False(ReferenceScanReporting.IsReported(-1));
        Assert.NotNull(ReferenceScanReporting.Describe(-1));
        Assert.Equal("不报告", ReferenceScanReporting.DescribeForLog(-1));
    }

    /// <summary>
    /// <c>0</c> 是合法值（确实一条记录都没有），必须算"已报告".
    /// </summary>
    [Fact]
    public void Zero_IsReported()
    {
        Assert.True(ReferenceScanReporting.IsReported(0));
        Assert.Null(ReferenceScanReporting.Describe(0));
        Assert.Equal("0", ReferenceScanReporting.DescribeForLog(0));
    }

    /// <summary>
    /// 正数算已报告，且不塞说明.
    /// </summary>
    [Fact]
    public void Positive_IsReportedWithoutNote()
    {
        Assert.True(ReferenceScanReporting.IsReported(2));
        Assert.Null(ReferenceScanReporting.Describe(2));
        Assert.Equal("2", ReferenceScanReporting.DescribeForLog(2));
    }

    /// <summary>
    /// 说明文案必须点明"不是扫了 0 条"，并指向真正的完整性字段.
    /// </summary>
    [Fact]
    public void Note_ExplainsWhatToUseInstead()
    {
        var note = ReferenceScanReporting.Describe(-1);

        Assert.Contains("不是", note, StringComparison.Ordinal);
        Assert.Contains("referenceSetComplete", note, StringComparison.Ordinal);
        Assert.Contains("recordsUnreadable", note, StringComparison.Ordinal);
    }
}
