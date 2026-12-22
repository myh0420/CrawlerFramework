// <copyright file="ConfigCenterChangeDetectorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Configuration;

using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

/// <summary>
/// <see cref="ConfigCenterChangeDetector"/>：把"改了但不会生效"的静默无效换成明确拒绝.
/// </summary>
/// <remarks>
/// <para><c>ConfigCenter</c> 决定"配置从哪里读"，只在启动时由 <c>ConfigServiceFactory</c> 选定一次。
/// 写路径不合并这一段，所以通过 <c>POST /api/config</c> 改它以前是**静默无效**：接口回 success，
/// 实际什么都没发生。</para>
/// <para>这批用例钉住三件事：不误报（GET→POST 原样回传要放行）、能报（每个字段都能点名）、
/// 不泄露（token 换了只说"被修改"，不回显值）。</para>
/// </remarks>
public sealed class ConfigCenterChangeDetectorTests
{
    /// <summary>
    /// 原样回传（GET 拿到什么就 POST 什么）：没有差异，必须放行.
    /// </summary>
    [Fact]
    public void IdenticalSections_ReportNoChange()
    {
        var current = new ConfigCenterConfig();
        var incoming = new ConfigCenterConfig();

        Assert.Empty(ConfigCenterChangeDetector.DescribeChanges(current, incoming));
    }

    /// <summary>
    /// 两边都是 null：按默认实例比较，不算差异（配合整节 null 的补齐口径）.
    /// </summary>
    [Fact]
    public void NullSections_TreatedAsDefaults_ReportNoChange()
    {
        Assert.Empty(ConfigCenterChangeDetector.DescribeChanges(null, null));
        Assert.Empty(ConfigCenterChangeDetector.DescribeChanges(null, new ConfigCenterConfig()));
        Assert.Empty(ConfigCenterChangeDetector.DescribeChanges(new ConfigCenterConfig(), null));
    }

    /// <summary>
    /// 开关翻转要点名.
    /// </summary>
    [Fact]
    public void EnabledFlip_IsReported()
    {
        var current = new ConfigCenterConfig();

        var changes = ConfigCenterChangeDetector.DescribeChanges(current, new ConfigCenterConfig { Enabled = true });

        Assert.Contains(changes, c => c.Contains("configCenter.enabled", StringComparison.Ordinal) && c.Contains("-> True", StringComparison.Ordinal));
    }

    /// <summary>
    /// 类型与 Consul 连接参数：逐个字段点名.
    /// </summary>
    [Fact]
    public void ConnectionFields_AreReportedIndividually()
    {
        var incoming = new ConfigCenterConfig
        {
            Type = "Etcd",
            Consul = new ConsulConfig
            {
                Address = "http://consul.internal:8500",
                ConfigPrefix = "other/prefix",
                RefreshIntervalSeconds = 5,
                Datacenter = "dc2",
            },
        };

        var changes = ConfigCenterChangeDetector.DescribeChanges(new ConfigCenterConfig(), incoming);

        Assert.Contains(changes, c => c.Contains("configCenter.type", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Contains("configCenter.consul.address", StringComparison.Ordinal) && c.Contains("consul.internal", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Contains("configCenter.consul.configPrefix", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Contains("configCenter.consul.refreshIntervalSeconds", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Contains("configCenter.consul.datacenter", StringComparison.Ordinal));
    }

    /// <summary>
    /// token 被改：只说"被修改"，绝不回显值（回显也是泄露）.
    /// </summary>
    [Fact]
    public void TokenChange_IsReportedWithoutEchoingValue()
    {
        var current = new ConfigCenterConfig
        {
            Consul = new ConsulConfig { Token = "old-secret-token" },
        };
        var incoming = new ConfigCenterConfig
        {
            Consul = new ConsulConfig { Token = "new-secret-token" },
        };

        var changes = ConfigCenterChangeDetector.DescribeChanges(current, incoming);

        var entry = Assert.Single(changes);
        Assert.Contains("token", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("old-secret-token", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("new-secret-token", entry, StringComparison.Ordinal);
    }

    /// <summary>
    /// 空字符串与默认值不算改：<c>""</c> 和未设置是同一件事.
    /// </summary>
    [Fact]
    public void EmptyStrings_AreNotTreatedAsChanges()
    {
        var current = new ConfigCenterConfig { Consul = new ConsulConfig { Datacenter = string.Empty, Token = string.Empty } };
        var incoming = new ConfigCenterConfig { Consul = new ConsulConfig { Datacenter = string.Empty, Token = string.Empty } };

        Assert.Empty(ConfigCenterChangeDetector.DescribeChanges(current, incoming));
    }
}
