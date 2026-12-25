using System;
using System.IO;
using CrawlerFramework.CrawlerCore.Diagnostics;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Diagnostics;

/// <summary>
/// 回给调用方的错误文本：抹掉本机路径、压成一行、限长；但业务语义与异常类型要留住。
/// </summary>
public sealed class SafeErrorTextTests
{
    [Fact]
    public void WindowsAbsolutePath_IsReplaced()
    {
        var raw = @"Access to the path 'D:\Work\NET_Work\CrawlerFramework\data\metadata\url_states' is denied.";

        var safe = SafeErrorText.Sanitize(raw);

        Assert.DoesNotContain(@"D:\", safe, StringComparison.Ordinal);
        Assert.DoesNotContain("url_states", safe, StringComparison.Ordinal);
        Assert.Contains("<path>", safe, StringComparison.Ordinal);

        // 语义要留住：调用方仍能看出是权限问题
        Assert.Contains("is denied", safe, StringComparison.Ordinal);
    }

    [Fact]
    public void UncPath_IsReplaced()
    {
        var raw = @"Cannot open \\fileserver\share\crawler\data\content\a.html";

        var safe = SafeErrorText.Sanitize(raw);

        Assert.DoesNotContain("fileserver", safe, StringComparison.Ordinal);
        Assert.Contains("<path>", safe, StringComparison.Ordinal);
    }

    [Fact]
    public void UnixAbsolutePath_IsReplaced()
    {
        var raw = "Could not write /var/lib/crawler/data/content/1.html (permission denied)";

        var safe = SafeErrorText.Sanitize(raw);

        Assert.DoesNotContain("/var/lib", safe, StringComparison.Ordinal);
        Assert.Contains("<path>", safe, StringComparison.Ordinal);
        Assert.Contains("permission denied", safe, StringComparison.Ordinal);
    }

    [Fact]
    public void Url_IsNotMistakenForUnixPath()
    {
        // 排障最需要的一句话里经常带 URL，URL 不能被抹成 <path>
        var raw = "GET http://127.0.0.1:8991/page failed: connection reset";

        var safe = SafeErrorText.Sanitize(raw);

        Assert.Contains("http://127.0.0.1:8991/page", safe, StringComparison.Ordinal);
        Assert.DoesNotContain("<path>", safe, StringComparison.Ordinal);
    }

    [Fact]
    public void MultilineMessage_IsCollapsedToOneLine()
    {
        var raw = "first line\r\nsecond line\nthird line";

        var safe = SafeErrorText.Sanitize(raw);

        Assert.DoesNotContain("\n", safe, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", safe, StringComparison.Ordinal);
        Assert.Equal("first line second line third line", safe);
    }

    [Fact]
    public void OverlongMessage_IsTruncated()
    {
        var raw = new string('x', SafeErrorText.MaxLength + 50);

        var safe = SafeErrorText.Sanitize(raw);

        Assert.Equal(SafeErrorText.MaxLength + 1, safe.Length);
        Assert.EndsWith("…", safe, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyMessage_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, SafeErrorText.Sanitize(null));
        Assert.Equal(string.Empty, SafeErrorText.Sanitize("   "));
    }

    [Fact]
    public void From_KeepsExceptionTypeName()
    {
        var ex = new UnauthorizedAccessException(@"Access to the path 'C:\secret\data' is denied.");

        var text = SafeErrorText.From(ex);

        Assert.StartsWith("UnauthorizedAccessException: ", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\secret", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RealIoException_LeaksNoAbsolutePath()
    {
        // 用真实 IO 异常构造，避免只测手写字符串；路径里放一个唯一标记，抹干净后标记必然消失
        var marker = "crawler-safe-error-" + Guid.NewGuid().ToString("N");
        var missing = Path.Combine(Path.GetTempPath(), marker, "page.html");

        // 目录不存在时 Windows 抛 DirectoryNotFoundException、Linux 抛 FileNotFoundException，都算 IOException
        var ex = Assert.ThrowsAny<IOException>(() => File.ReadAllText(missing));
        var text = SafeErrorText.From(ex);

        Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
        Assert.Contains("<path>", text, StringComparison.Ordinal);
    }
}
