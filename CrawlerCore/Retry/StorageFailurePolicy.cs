namespace CrawlerFramework.CrawlerCore.Retry;

/// <summary>
/// 存储失败的可重投判定：按异常类型区分「等一会儿可能就好了」与「再试一百次也一样」.
/// </summary>
/// <remarks>
/// <para>
/// 第 72 项把存储阶段纳入失败账本时统一按可重投上报，结果是权限类错误也要把重试预算烧完才进死信：
/// 实测把存储目录设成拒写（<see cref="UnauthorizedAccessException"/>）后，一个页面被请求 4 次、
/// 产生 3 条 deferred 才落进死信。权限、路径不存在、路径过长这类问题是确定性的 —— 同一份配置下
/// 重试不会改变结果，只会白打目标站点、把"重投中"那一栏灌满噪声。
/// </para>
/// <para>
/// 反过来，句柄占用、瞬时 I/O 错误、后端超时属于"等一会儿可能就好"，必须留着重投机会，
/// 否则一次偶发抖动就会把页面丢进死信。未知异常按可重投处理：宁可多试一次由预算兜住，
/// 也不要因为一个没预料到的异常类型就把页面丢掉。
/// </para>
/// </remarks>
public static class StorageFailurePolicy
{
    /// <summary>
    /// Windows 的 ERROR_DISK_FULL（0x70）。磁盘满不是"等一会儿就好"，但也不该丢掉，直接判永久失败并说明原因.
    /// </summary>
    private const int ErrorDiskFull = unchecked((int)0x80070070);

    /// <summary>
    /// 判断这条存储异常还值不值得重投.
    /// </summary>
    /// <param name="exception">存储阶段抛出的异常.</param>
    /// <returns>true 表示可以重投（由调度器重试预算控制次数），false 表示直接进死信.</returns>
    public static bool IsRetryable(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            // 确定性失败：权限、路径、平台不支持、参数非法 —— 重试不会改变结论
            UnauthorizedAccessException => false,
            DirectoryNotFoundException => false,
            PathTooLongException => false,
            NotSupportedException => false,

            // 磁盘满：等一会儿也不会好（要人清理），但要在原因里说清楚
            IOException io when io.HResult == ErrorDiskFull => false,

            // 瞬时 I/O：句柄被占、网络盘抖动、管道断开
            IOException => true,

            // 后端超时（SQLite 锁等待、远程库超时）
            TimeoutException => true,

            // 未知异常先按可重投走，由调度器预算兜住，避免丢页
            _ => true,
        };
    }

    /// <summary>
    /// 给失败原因补一句判定，方便在账本/日志里一眼看出为什么重投或不重投.
    /// </summary>
    /// <param name="exception">存储阶段抛出的异常.</param>
    /// <returns>形如 <c>permanent</c> / <c>transient</c> 的标注.</returns>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is IOException io && io.HResult == ErrorDiskFull)
        {
            return "permanent: disk full";
        }

        return IsRetryable(exception) ? "transient" : "permanent";
    }
}
