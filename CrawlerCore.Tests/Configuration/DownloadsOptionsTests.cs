using CrawlerFramework.CrawlerCore.Utils;
using CrawlerFramework.CrawlerDownloader;
using CrawlerFramework.CrawlerDownloader.Services;
using CrawlerFramework.CrawlerEntity.Configuration;
using CrawlerFramework.CrawlerEntity.Storage;
using CrawlerFramework.CrawlerServiceDependencyInjection.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Configuration;

/// <summary>
/// crawlerConfig:Downloads 的读取与下落：缺配置不动默认值、坏值降级、0 是合法写法。
/// </summary>
public sealed class DownloadsOptionsTests : IDisposable
{
    private readonly string blobRoot = Path.Combine(Path.GetTempPath(), "crawler-download-options", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.blobRoot))
        {
            Directory.Delete(this.blobRoot, recursive: true);
        }
    }

    [Fact]
    public void MissingSection_ReturnsNull()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        Assert.Null(DownloadsOptionsBinder.Read(configuration.GetSection("crawlerConfig:Downloads")));
        Assert.Null(DownloadsOptionsBinder.Read(configuration.GetSection("crawlerConfig:Nothing")));
    }

    [Fact]
    public void ConfiguredValues_AreParsed()
    {
        var config = DownloadsOptionsBinder.Read(this.Section(new Dictionary<string, string?>
        {
            ["maxContentBytes"] = "2097152",
            ["maxInlineBytes"] = "0",
            ["maxFileBytes"] = "1048576",
            ["includeRawData"] = "false",
            ["partialRetentionHours"] = "6",
        }));

        Assert.NotNull(config);
        Assert.Equal(2L * 1024 * 1024, config!.MaxContentBytes);
        Assert.Equal(0, config.MaxInlineBytes);
        Assert.Equal(1024 * 1024, config.MaxFileBytes);
        Assert.False(config.IncludeRawData);
        Assert.Equal(6, config.PartialRetentionHours);
    }

    [Fact]
    public void InvalidValues_FallBackToDefaults()
    {
        var config = DownloadsOptionsBinder.Read(this.Section(new Dictionary<string, string?>
        {
            ["maxContentBytes"] = "abc",
            ["maxInlineBytes"] = "-1",
            ["maxFileBytes"] = "0",
            ["includeRawData"] = "not-a-bool",
            ["partialRetentionHours"] = "0",
        }));

        var fallback = new DownloadsConfig();
        Assert.NotNull(config);
        Assert.Equal(fallback.MaxContentBytes, config!.MaxContentBytes);
        Assert.Equal(fallback.MaxInlineBytes, config.MaxInlineBytes);
        Assert.Equal(fallback.MaxFileBytes, config.MaxFileBytes);
        Assert.False(config.IncludeRawData);
        Assert.Equal(fallback.PartialRetentionHours, config.PartialRetentionHours);
    }

    [Fact]
    public void Apply_SetsDownloaderProperties()
    {
        var downloader = this.CreateDownloader();
        var config = new DownloadsConfig
        {
            MaxContentBytes = 4096,
            MaxInlineBytes = 0,
            MaxFileBytes = 8192,
            IncludeRawData = false,
            PartialRetentionHours = 2,
        };

        DownloadsOptionsBinder.Apply(downloader, config);

        Assert.Equal(4096, downloader.MaxContentBytes);
        Assert.Equal(0, downloader.MaxInlineBytes);
        Assert.Equal(8192, downloader.MaxFileBytes);
        Assert.False(downloader.IncludeRawData);
        Assert.Equal(TimeSpan.FromHours(2), downloader.PartialRetention);
    }

    [Fact]
    public void Apply_Null_LeavesDefaults()
    {
        var downloader = this.CreateDownloader();
        var before = downloader.MaxContentBytes;

        DownloadsOptionsBinder.Apply(downloader, null);

        Assert.Equal(before, downloader.MaxContentBytes);
        Assert.False(downloader.IncludeRawData);
    }

    [Fact]
    public void Defaults_DoNotKeepRawData()
    {
        Assert.False(new DownloadsConfig().IncludeRawData);
        Assert.False(this.CreateDownloader().IncludeRawData);
    }

    private IConfigurationSection Section(Dictionary<string, string?> values)
    {
        var prefixed = values.ToDictionary(pair => "crawlerConfig:Downloads:" + pair.Key, pair => pair.Value);
        return new ConfigurationBuilder()
            .AddInMemoryCollection(prefixed)
            .Build()
            .GetSection("crawlerConfig:Downloads");
    }

    private AdvancedDownloader CreateDownloader()
    {
        var config = new AdvancedCrawlConfiguration
        {
            RespectRobotsTxt = false,
            EnableAntiBotDetection = false,
            MaxConcurrentTasks = 2,
        };

        return new AdvancedDownloader(
            NullLogger<AdvancedDownloader>.Instance,
            config,
            new SimpleHttpClientManager(maxClients: 2),
            new RotatingUserAgentService(null),
            new ProxyManager(null),
            blobStore: new ContentBlobStore(this.blobRoot));
    }
}