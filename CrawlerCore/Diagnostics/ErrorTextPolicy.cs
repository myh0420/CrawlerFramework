namespace CrawlerFramework.CrawlerCore.Diagnostics;

/// <summary>
/// 错误文本的暴露级别：这条消息是回给调用方，还是只该进日志.
/// </summary>
public enum ErrorExposure
{
    /// <summary>回给调用方：参数错误、状态冲突这类"用户能自己处理"的消息.</summary>
    User,

    /// <summary>只进日志：I/O、权限、数据库、空引用这类带本机或内部分布的消息.</summary>
    Log,
}

/// <summary>
/// 决定一条异常的消息能不能给调用方看，并把 traceId 写进响应.
/// </summary>
/// <remarks>
/// <para>
/// 第 74 项做的是"脱敏"：抹掉路径但保留原文，因为异常消息排障价值高。本项再往前一步做"分级"：
/// 参数错误这类消息是写给调用方的，原样（脱敏后）回；而 I/O、权限、SQL 一类消息即便抹了路径，
/// 也仍可能带出内部结构（表名、连接串片段、目录层级），默认不回给调用方，只留一句固定文案 + traceId。
/// </para>
/// <para>
/// 分级按异常类型判定而不是按文案关键词：类型是写代码的人定的，文案是可变的。
/// 任何"新类型"默认落到 <see cref="ErrorExposure.Log"/>——宁可少给一句提示，也不要默认把内部消息抛出去。
/// </para>
/// </remarks>
public static class ErrorTextPolicy
{
    /// <summary>分级文案：调用方拿不到原文时看到的那句话（不含路径、不含异常原文）.</summary>
    public const string LogOnlyText = "服务端内部错误，详情见服务端日志";

    /// <summary>
    /// 判定这条异常的消息能否回给调用方.
    /// </summary>
    /// <param name="exception">异常.</param>
    /// <returns>暴露级别.</returns>
    public static ErrorExposure Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            // 参数/状态类：消息本来就是写给调用方的（"id 不能为空"、"目标只支持 all/rawdata/blobs"）
            // 业务自定义异常 UntrustedReferenceSetException 继承自 InvalidOperationException，已由这一 arm 覆盖
            ArgumentException => ErrorExposure.User,
            InvalidOperationException => ErrorExposure.User,
            NotSupportedException => ErrorExposure.User,
            FormatException => ErrorExposure.User,

            // 其余（IO/权限/超时/数据库/空引用…）一律只进日志
            _ => ErrorExposure.Log,
        };
    }

    /// <summary>
    /// 生成回给调用方的错误文案.
    /// </summary>
    /// <param name="exception">异常.</param>
    /// <param name="traceId">追踪 id（与日志关联）.</param>
    /// <returns>调用方可见的文案；<see cref="ErrorExposure.Log"/> 级别下只含固定文案与 traceId.</returns>
    public static string Describe(Exception exception, string? traceId)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (Classify(exception) == ErrorExposure.User)
        {
            return SafeErrorText.Sanitize(exception.Message);
        }

        return string.IsNullOrWhiteSpace(traceId)
            ? LogOnlyText
            : $"{LogOnlyText}（traceId: {traceId}）";
    }
}
