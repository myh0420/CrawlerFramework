namespace CrawlerFramework.CrawlerCore.Diagnostics;

/// <summary>
/// 判断一条异常是不是「存储读不动」这一类，用于把读端点从 500 降级成 503 + 可重试提示.
/// </summary>
/// <remarks>
/// <para>
/// 第 72~75 项解决了"写不动"（存储阶段失败进账本、按类型判可重投）与"写不动时面板自己看不见自己"的问题，
/// 但**读**这一侧还留着：存储目录被改权限、磁盘被摘、后端超时时，<c>/statistics</c>、<c>/urls</c>、
/// <c>/urls/{url}</c> 三个读端点仍然整体 500。500 的语义是"服务端代码有 bug"，
/// 而这里的真相是"数据源暂时读不到、过一会儿再来"，面板与调用方应该据此重试而不是报故障。
/// </para>
/// <para>
/// 只认 I/O 与超时这一类：<see cref="ArgumentException"/>、<see cref="NullReferenceException"/>
/// 这种是代码缺陷，仍然走 500，不能被降级掩盖。
/// </para>
/// </remarks>
public static class StorageReadFailure
{
    /// <summary>降级时给调用方看的固定说明（不含路径、不含后端名）.</summary>
    public const string Note = "存储读取失败（磁盘/权限/后端超时）：历史数据暂时不可用，稍后重试";

    /// <summary>建议的重试间隔（秒），写进 <c>Retry-After</c>.</summary>
    public const int RetryAfterSeconds = 5;

    /// <summary>
    /// 这条异常是否属于"存储读不动".
    /// </summary>
    /// <param name="exception">读端点抛出的异常.</param>
    /// <returns>true 表示可以降级成 503 让调用方重试.</returns>
    public static bool IsReadFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            UnauthorizedAccessException => true,
            DirectoryNotFoundException => true,
            PathTooLongException => true,
            IOException => true,
            TimeoutException => true,
            _ => false,
        };
    }
}
