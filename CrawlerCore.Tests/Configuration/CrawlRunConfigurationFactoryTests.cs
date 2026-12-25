using CrawlerFramework.CrawlerCore.Configuration;
using CrawlerFramework.CrawlerEntity.Configuration;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// <see cref="CrawlRunConfigurationFactory"/> 的映射回归测试。
/// 来源是一个真实缺陷：监控页的 Start 按钮走过一份硬编码配置
/// （<c>SeedUrls = ["https://example.com"]</c>、深度 2、并发 5），
/// 于是配置页里填的种子、深度、并发对启动一律无效，页面上只看到"跑完了、列表是空的"。
/// </summary>
public sealed class CrawlRunConfigurationFactoryTests
{
    [Fact]
    public void FromAppConfig_MapsSeedsAndBasicRange()
    {
        var section = new CrawlerConfigSection
        {
            Basic = new BasicConfig
            {
                MaxConcurrentTasks = 7,
                MaxDepth = 4,
                MaxPages = 321,
                RequestDelay = TimeSpan.FromMilliseconds(750),
                TimeoutSeconds = 45,
                RespectRobotsTxt = false,
                FollowRedirects = false,
                PerDomainMaxConcurrency = 3,
            },
            Seeds = new SeedsConfig
            {
                SeedUrls = ["https://a.example/1", "https://b.example/2"],
            },
        };

        var run = CrawlRunConfigurationFactory.FromAppConfig(section);

        Assert.Equal(["https://a.example/1", "https://b.example/2"], run.SeedUrls);
        Assert.Equal(7, run.MaxConcurrentTasks);
        Assert.Equal(4, run.MaxDepth);
        Assert.Equal(321, run.MaxPages);
        Assert.Equal(TimeSpan.FromMilliseconds(750), run.RequestDelay);
        Assert.Equal(45, run.TimeoutSeconds);
        Assert.False(run.RespectRobotsTxt);
        Assert.False(run.FollowRedirects);
        Assert.Equal(3, run.PerDomainMaxConcurrency);
    }

    [Fact]
    public void FromAppConfig_MapsDomainsPerformanceAndDownloads()
    {
        var section = new CrawlerConfigSection
        {
            Domains = new DomainsConfig
            {
                AllowedDomains = ["example.com", "*.example.org"],
                BlockedPatterns = ["/admin", "/login"],
            },
            Performance = new PerformanceConfig
            {
                MemoryLimitMB = 800,
                MaxQueueSize = 4321,
                EnableCompression = false,
            },
            Downloads = new DownloadsConfig { IncludeRawData = true },
        };

        var run = CrawlRunConfigurationFactory.FromAppConfig(section);

        Assert.Equal(new[] { "example.com", "*.example.org" }, run.AllowedDomains);
        Assert.Equal(new[] { "/admin", "/login" }, run.BlockedPatterns);
        Assert.Equal(800, run.MemoryLimitMB);
        Assert.Equal(4321, run.MaxQueueSize);
        Assert.False(run.EnableCompression);
        Assert.True(run.IncludeRawData);
    }

    [Fact]
    public void FromAppConfig_MapsAntiBotRetryAndDedup()
    {
        var section = new CrawlerConfigSection
        {
            AntiBot = new AntiBotConfig
            {
                EnableDetection = false,
                RetryPolicy = new RetryPolicyConfig
                {
                    MaxRetries = 5,
                    InitialDelay = TimeSpan.FromSeconds(3),
                    BackoffMultiplier = 1.5,
                    MaxDelay = TimeSpan.FromSeconds(45),
                },
            },
            DataProcessing = new DataProcessingConfig
            {
                RemoveDuplicateContent = false,
                MinDuplicateChars = 512,
                DedupScope = "host",
                DedupHostRules = [new DedupHostRuleConfig { Host = "example.com", Enabled = true, MinDuplicateChars = 128, Scope = "global" }],
                RemoveScriptsAndStyles = false,
                NormalizeText = false,
                MinContentLength = 42,
            },
        };

        var run = CrawlRunConfigurationFactory.FromAppConfig(section);

        Assert.False(run.EnableAntiBotDetection);
        Assert.Equal(5, run.RetryPolicy.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(3), run.RetryPolicy.InitialDelay);
        Assert.Equal(1.5, run.RetryPolicy.BackoffMultiplier);
        Assert.Equal(TimeSpan.FromSeconds(45), run.RetryPolicy.MaxDelay);

        Assert.False(run.DataCleaningSettings.RemoveDuplicateContent);
        Assert.Equal(512, run.DataCleaningSettings.MinDuplicateChars);
        Assert.Equal("host", run.DataCleaningSettings.DedupScope);
        var rule = Assert.Single(run.DataCleaningSettings.DedupHostRules);
        Assert.Equal("example.com", rule.Host);
        Assert.Equal(128, rule.MinDuplicateChars);
        Assert.False(run.DataCleaningSettings.RemoveScriptsAndStyles);
        Assert.False(run.DataCleaningSettings.NormalizeText);
        Assert.Equal(42, run.DataCleaningSettings.MinContentLength);
    }

    [Fact]
    public void FromAppConfig_NoSeeds_StaysEmpty()
    {
        // 空种子必须原样留空，由调用方决定是拒绝还是兜底：
        // 工厂里塞一个默认示例域名，就是"点启动抓 example.com"这个缺陷的复现方式
        var run = CrawlRunConfigurationFactory.FromAppConfig(new CrawlerConfigSection());

        Assert.Empty(run.SeedUrls);
    }

    [Fact]
    public void FromAppConfig_LeavesHeadlessAndProxyUntouched()
    {
        // Headless / Proxy 的真身在 crawlerConfig:Headless、crawlerConfig:Proxy，
        // 运行配置里填非空值等于用一次启动盖掉运维在配置文件里的选择
        var run = CrawlRunConfigurationFactory.FromAppConfig(new CrawlerConfigSection());

        Assert.Null(run.EnableJavascript);
        Assert.Null(run.ProxySettings.Enabled);
    }
}
