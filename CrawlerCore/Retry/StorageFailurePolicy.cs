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
/// <para>
/// 第 78 项起分类表移到 <see cref="Diagnostics.StorageFailureClassifier"/>，与读侧的 503 降级同源。
/// 这里保留写侧的取舍：<b>只有确定性故障才判不重投</b>，其余（含未知/疑似缺陷）一律按可重投兜底，
/// 由调度器预算收口 —— 宁可多试一次，也不能因为一条没预料到的异常就把页面丢掉。
/// </para>
/// </remarks>
public static class StorageFailurePolicy
{
    /// <summary>
    /// 判断这条存储异常还值不值得重投.
    /// </summary>
    /// <param name="exception">存储阶段抛出的异常.</param>
    /// <returns>true 表示可以重投（由调度器重试预算控制次数），false 表示直接进死信.</returns>
    public static bool IsRetryable(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return Diagnostics.StorageFailureClassifier.Classify(exception)
            != Diagnostics.StorageFailureKind.Deterministic;
    }

    /// <summary>
    /// 给失败原因补一句判定，方便在账本/日志里一眼看出为什么重投或不重投.
    /// </summary>
    /// <param name="exception">存储阶段抛出的异常.</param>
    /// <returns>形如 <c>permanent</c> / <c>transient</c> 的标注.</returns>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is IOException io && io.HResult == Diagnostics.StorageFailureClassifier.ErrorDiskFull)
        {
            return "permanent: disk full";
        }

        return IsRetryable(exception) ? "transient" : "permanent";
    }
}
