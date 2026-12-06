// <copyright file="LlmRegistrationTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.AI;

using CrawlerFramework.CrawlerCore.AI;
using CrawlerFramework.CrawlerInterFaces.Interfaces;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// 验证 LLM 接入的容器装配：启用时替换 IAIHelper，未启用或配置不全时保持本地规则。
/// </summary>
public class LlmRegistrationTests
{
    [Fact]
    public void WhenEnabledAndConfigured_ResolvesLlmImplementation()
    {
        using var provider = BuildProvider(o =>
        {
            o.Enabled = true;
            o.BaseUrl = "http://127.0.0.1:8000/v1";
            o.Model = "qwen2.5-7b-instruct";
        });

        Assert.IsType<LlmAIHelper>(provider.GetRequiredService<IAIHelper>());
    }

    [Fact]
    public void WhenDisabled_KeepsRuleImplementation()
    {
        using var provider = BuildProvider(o => o.Enabled = false);

        Assert.IsType<AIAssistedHelper>(provider.GetRequiredService<IAIHelper>());
    }

    [Fact]
    public void WhenEnabledButModelMissing_KeepsRuleImplementation()
    {
        using var provider = BuildProvider(o =>
        {
            o.Enabled = true;
            o.BaseUrl = "http://127.0.0.1:8000/v1";
            o.Model = string.Empty;
        });

        Assert.IsType<AIAssistedHelper>(provider.GetRequiredService<IAIHelper>());
    }

    [Fact]
    public void LlmHelper_IsSingleton()
    {
        using var provider = BuildProvider(o =>
        {
            o.Enabled = true;
            o.BaseUrl = "http://127.0.0.1:8000/v1";
            o.Model = "m";
        });

        Assert.Same(provider.GetRequiredService<IAIHelper>(), provider.GetRequiredService<IAIHelper>());
    }

    private static ServiceProvider BuildProvider(Action<LlmOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddAdvancedCrawler();
        services.AddLlmAIHelper(configure);
        return services.BuildServiceProvider();
    }
}