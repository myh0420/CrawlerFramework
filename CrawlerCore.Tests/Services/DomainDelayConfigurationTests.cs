// <copyright file="DomainDelayConfigurationTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Services;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// crawlerConfig:Basic 的限速配置必须真正落到 <see cref="IDomainDelayManager"/> 上.
/// </summary>
/// <remarks>
/// 曾经的实现只从 IConfigService.GetCurrentConfig() 取值，而该单例工厂往往早于配置服务初始化，
/// 拿到的是 BasicConfig 默认值 500ms / 2，appsettings 里写的 requestDelay 被静默忽略。
/// </remarks>
public class DomainDelayConfigurationTests
{
    /// <summary>
    /// appsettings 里配置的 requestDelay 生效，而不是回落到 500ms 默认值.
    /// </summary>
    [Fact]
    public async Task RequestDelay_FromConfiguration_IsApplied()
    {
        var manager = BuildDelayManager(new Dictionary<string, string?>
        {
            ["crawlerConfig:Basic:requestDelay"] = "00:00:02",
            ["crawlerConfig:Basic:perDomainMaxConcurrency"] = "4",
        });

        await manager.RecordAccessAsync("cfg.example.com", "default");
        var remaining = manager.GetRemainingDelay("cfg.example.com", "default");

        Assert.True(remaining > TimeSpan.FromMilliseconds(1500), $"实际剩余 {remaining}");
        Assert.True(remaining <= TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// 未配置时保留库默认值，不因为缺配置把限速关掉.
    /// </summary>
    [Fact]
    public async Task MissingConfiguration_KeepsLibraryDefaults()
    {
        var manager = BuildDelayManager(new Dictionary<string, string?>());

        await manager.RecordAccessAsync("cfg2.example.com", "default");
        var remaining = manager.GetRemainingDelay("cfg2.example.com", "default");

        Assert.True(remaining > TimeSpan.Zero);
    }

    /// <summary>
    /// perDomainMaxConcurrency 同样按配置生效.
    /// </summary>
    [Fact]
    public async Task PerDomainMaxConcurrency_FromConfiguration_IsApplied()
    {
        var manager = BuildDelayManager(new Dictionary<string, string?>
        {
            ["crawlerConfig:Basic:requestDelay"] = "00:00:00.1000000",
            ["crawlerConfig:Basic:perDomainMaxConcurrency"] = "4",
        });

        for (var i = 0; i < 4; i++)
        {
            Assert.True(await manager.TryAcquireConcurrencyPermitAsync("cfg3.example.com"));
        }

        Assert.False(await manager.TryAcquireConcurrencyPermitAsync("cfg3.example.com"));
    }

    /// <summary>
    /// 纯毫秒数写法也认，避免配置成 "500" 时被静默忽略.
    /// </summary>
    [Fact]
    public void RequestDelay_PlainMilliseconds_IsApplied()
    {
        var manager = BuildDelayManager(new Dictionary<string, string?>
        {
            ["crawlerConfig:Basic:requestDelay"] = "700",
        });

        var gate = Assert.IsAssignableFrom<IAtomicDomainGate>(manager);
        var first = gate.TryReserveSlot("cfg4.example.com", "default");
        var second = gate.TryReserveSlot("cfg4.example.com", "default");

        Assert.True(first.Granted);
        Assert.False(second.Granted);
        Assert.True(second.Remaining > TimeSpan.FromMilliseconds(600));
    }

    /// <summary>
    /// requestDelay = 0 是"关闭每域名限速"的显式开关：连续两次都能立刻放行.
    /// </summary>
    [Fact]
    public void RequestDelay_Zero_DisablesRateLimit()
    {
        var manager = BuildDelayManager(new Dictionary<string, string?>
        {
            ["crawlerConfig:Basic:requestDelay"] = "00:00:00",
        });

        var gate = Assert.IsAssignableFrom<IAtomicDomainGate>(manager);
        var first = gate.TryReserveSlot("cfg5.example.com", "default");
        var second = gate.TryReserveSlot("cfg5.example.com", "default");

        Assert.True(first.Granted);
        Assert.True(second.Granted);
        Assert.Equal(TimeSpan.Zero, second.Remaining);
    }

    /// <summary>
    /// 关掉限速不影响封禁退避：站点回报过封禁之后该停还是得停.
    /// </summary>
    [Fact]
    public void RequestDelay_Zero_StillHonorsBlockBackoff()
    {
        var manager = BuildDelayManager(new Dictionary<string, string?>
        {
            ["crawlerConfig:Basic:requestDelay"] = "00:00:00",
            ["crawlerConfig:AntiBot:BlockBackoff:enabled"] = "true",
            ["crawlerConfig:AntiBot:BlockBackoff:baseCooldownSeconds"] = "30",
        });

        var gate = Assert.IsAssignableFrom<IAtomicDomainGate>(manager);
        manager.ReportBlock("cfg6.example.com");

        var decision = gate.TryReserveSlot("cfg6.example.com", "default");

        Assert.False(decision.Granted);
        Assert.True(decision.Remaining > TimeSpan.FromSeconds(25), $"实际剩余 {decision.Remaining}");
    }

    /// <summary>
    /// 负数不是"比不限速还快"，按配置错误处理：退回 1 秒而不是放行.
    /// </summary>
    [Fact]
    public void RequestDelay_Negative_FallsBackToOneSecond()
    {
        var manager = BuildDelayManager(new Dictionary<string, string?>
        {
            ["crawlerConfig:Basic:requestDelay"] = "-00:00:05",
        });

        var gate = Assert.IsAssignableFrom<IAtomicDomainGate>(manager);
        Assert.True(gate.TryReserveSlot("cfg7.example.com", "default").Granted);

        var second = gate.TryReserveSlot("cfg7.example.com", "default");
        Assert.False(second.Granted);
        Assert.True(second.Remaining > TimeSpan.FromMilliseconds(900), $"实际剩余 {second.Remaining}");
    }

    private static IDomainDelayManager BuildDelayManager(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddCrawlerCore();

        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IDomainDelayManager>();
    }
}