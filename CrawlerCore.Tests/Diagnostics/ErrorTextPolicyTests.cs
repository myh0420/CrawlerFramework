using System;
using System.IO;
using CrawlerFramework.CrawlerCore.Diagnostics;
using Xunit;

namespace CrawlerFramework.CrawlerCore.Tests.Diagnostics;

/// <summary>
/// 错误分级：参数/状态类消息给调用方看，I/O 与权限类只进日志 + traceId。
/// </summary>
public sealed class ErrorTextPolicyTests
{
    [Fact]
    public void ArgumentException_IsUserFacing()
    {
        Assert.Equal(ErrorExposure.User, ErrorTextPolicy.Classify(new ArgumentException("id 不能为空")));
    }

    [Fact]
    public void InvalidOperationException_IsUserFacing()
    {
        Assert.Equal(ErrorExposure.User, ErrorTextPolicy.Classify(new InvalidOperationException("target 只支持 all / rawdata / blobs")));
    }

    [Fact]
    public void IoAndPermissionExceptions_AreLogOnly()
    {
        Assert.Equal(ErrorExposure.Log, ErrorTextPolicy.Classify(new UnauthorizedAccessException("denied")));
        Assert.Equal(ErrorExposure.Log, ErrorTextPolicy.Classify(new IOException("pipe broken")));
        Assert.Equal(ErrorExposure.Log, ErrorTextPolicy.Classify(new TimeoutException("db timeout")));
        Assert.Equal(ErrorExposure.Log, ErrorTextPolicy.Classify(new NullReferenceException()));
    }

    [Fact]
    public void UserFacingMessage_IsReturnedSanitized()
    {
        var ex = new ArgumentException(@"路径 C:\secret\data 不合法");

        var text = ErrorTextPolicy.Describe(ex, "trace-1");

        Assert.Contains("不合法", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("trace-1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void LogOnlyMessage_IsReplacedByFixedTextWithTraceId()
    {
        var ex = new UnauthorizedAccessException(@"Access to the path 'D:\secret\data' is denied.");

        var text = ErrorTextPolicy.Describe(ex, "trace-9");

        Assert.DoesNotContain("D:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("denied", text, StringComparison.Ordinal);
        Assert.Contains(ErrorTextPolicy.LogOnlyText, text, StringComparison.Ordinal);
        Assert.Contains("trace-9", text, StringComparison.Ordinal);
    }

    [Fact]
    public void LogOnlyMessage_WithoutTraceId_IsStillReadable()
    {
        var text = ErrorTextPolicy.Describe(new IOException("x"), null);

        Assert.Equal(ErrorTextPolicy.LogOnlyText, text);
    }
}
