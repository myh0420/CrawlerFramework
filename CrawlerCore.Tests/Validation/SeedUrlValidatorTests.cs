namespace CrawlerFramework.CrawlerCore.Tests.Validation;

using CrawlerFramework.CrawlerCore.Validation;
using Xunit;

/// <summary>
/// 种子 URL 校验：合法的原样放行（去空白/去重），非法的一律抛 <see cref="ArgumentException"/>.
/// </summary>
public class SeedUrlValidatorTests
{
    [Fact]
    public void Normalize_KeepsHttpAndHttpsUrls()
    {
        var result = SeedUrlValidator.Normalize(["http://a.test/1", "https://b.test/2"]);

        Assert.Equal(["http://a.test/1", "https://b.test/2"], result);
    }

    [Fact]
    public void Normalize_TrimsWhitespace()
    {
        var result = SeedUrlValidator.Normalize(["  https://a.test/x  "]);

        Assert.Equal("https://a.test/x", Assert.Single(result));
    }

    [Fact]
    public void Normalize_DeduplicatesKeepingFirstOccurrence()
    {
        var result = SeedUrlValidator.Normalize(["https://a.test/1", "https://a.test/1", "https://b.test/2"]);

        Assert.Equal(["https://a.test/1", "https://b.test/2"], result);
    }

    [Fact]
    public void Normalize_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Empty(SeedUrlValidator.Normalize(null));
        Assert.Empty(SeedUrlValidator.Normalize([]));
    }

    [Fact]
    public void Normalize_RejectsRelativeUrl()
    {
        var ex = Assert.Throws<ArgumentException>(() => SeedUrlValidator.Normalize(["notaurl"]));

        // 报错要指出是哪一条，调用方才能改：只给一句"URL 非法"等于没给信息
        Assert.Contains("seedUrls[0]", ex.Message, StringComparison.Ordinal);
        Assert.Contains("notaurl", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Normalize_RejectsNonHttpScheme()
    {
        var ex = Assert.Throws<ArgumentException>(() => SeedUrlValidator.Normalize(["ftp://a.test/file"]));

        Assert.Contains("只支持 http/https", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Normalize_RejectsBlankEntry_AndReportsItsIndex()
    {
        var ex = Assert.Throws<ArgumentException>(() => SeedUrlValidator.Normalize(["https://a.test/1", "   "]));

        Assert.Contains("seedUrls[1]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Normalize_RejectsNullEntry()
    {
        var ex = Assert.Throws<ArgumentException>(() => SeedUrlValidator.Normalize(["   ", null!]));

        // 第一条就先抛了，索引必须是 0
        Assert.Contains("seedUrls[0]", ex.Message, StringComparison.Ordinal);
    }
}
