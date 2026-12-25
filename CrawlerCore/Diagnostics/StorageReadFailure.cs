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
/// 第 78 项起本类不再自带白名单，判定统一交给 <see cref="StorageFailureClassifier"/> ——
/// 之前这里只认 <see cref="System.IO.IOException"/> 一族，而写侧的 <c>StorageFailurePolicy</c>
/// 是另一套结论，两边对"权限被拒"给出相反答案。现在两边同源。
/// </para>
/// </remarks>
public static class StorageReadFailure
{
    /// <summary>建议的重试间隔（秒），仅对可重试的瞬时故障写进 <c>Retry-After</c>.</summary>
    /// <remarks>
    /// 确定性故障（权限/路径/容量）不写 <c>Retry-After</c>：承诺"5 秒后再来"而实际永远好不了，
    /// 就是把面板按在地上反复重试。
    /// <para>
    /// 数值定义在第 86 项建的 <see cref="StorageRetryAfter"/> 里，与"初始化中"共用同一档 ——
    /// 对调用方这两件事一样：过一会儿再来。
    /// </para>
    /// </remarks>
    public const int RetryAfterSeconds = StorageRetryAfter.ReadTransientSeconds;

    /// <summary>给调用方看的固定说明（不含路径、不含后端名）.</summary>
    public const string Note = "存储读取失败（磁盘/权限/后端超时）：历史数据暂时不可用，稍后重试";

    /// <summary>
    /// 这条异常是否属于"存储读不动".
    /// </summary>
    /// <param name="exception">读端点抛出的异常.</param>
    /// <returns>true 表示可以降级成 503 让调用方重试.</returns>
    public static bool IsReadFailure(Exception exception)
        => StorageFailureClassifier.IsStorageFault(exception);

    /// <summary>
    /// 这条读故障是否值得重试；false 表示要人处理（改权限、腾空间、修路径）.
    /// </summary>
    /// <param name="exception">读端点抛出的异常.</param>
    /// <returns>true 表示瞬时故障.</returns>
    public static bool IsRetryable(Exception exception)
        => StorageFailureClassifier.IsRetryable(exception);
}
