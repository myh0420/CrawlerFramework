namespace CrawlerFramework.CrawlerCore.Diagnostics;

/// <summary>
/// 503「存储暂时不可用」的统一正文：初始化中与读取失败共用同一组字段，面板只需认一套.
/// </summary>
/// <remarks>
/// <para>
/// 第 76 项之前有两条互不相干的 503：<c>StorageGateResponse.Create</c>（初始化没完，字段是
/// <c>storageState</c> / <c>storageInitSeconds</c> / <c>hint</c>）与 <c>ErrorResponses.StorageUnavailable</c>
/// （初始化完了但读不动，字段是 <c>storageAvailable</c> / <c>storageState:"Unreadable"</c> / <c>traceId</c>）。
/// 同一个状态码两种说法，面板要写两套判断，调用方要猜哪个字段一定有。
/// </para>
/// <para>
/// 这里把两种情形收成一条：所有字段恒定存在（不可用的用 null / false 占位），
/// 差别只在 <see cref="StorageState"/>（<c>Initializing</c> / <c>Failed</c> / <c>Unreadable</c>）、
/// <see cref="StorageInitSeconds"/>（读失败时为 null）与 <see cref="Hint"/>。
/// 放在 Core 里是为了能单测 —— 它是纯数据，不碰 HttpContext。
/// </para>
/// <para>
/// 第 78 项加 <see cref="Retryable"/>：权限被拒、路径过长、磁盘满这类确定性故障<b>不会自己好</b>，
/// 若照旧答 503 + <c>Retry-After: 5</c>，面板会每 5 秒重试一次、永远等不到。
/// 现在这类故障 <see cref="Retryable"/> 为 false，<see cref="RetryAfterSeconds"/> 为 null，
/// 响应头也不带 <c>Retry-After</c> —— 不提"多久之后再来"，因为再来也没用。
/// </para>
/// <para>
/// 用普通类而不是 record：本项目的 StyleCop 版本对 record 会抛 SA1201 分析器异常（AD0001），
/// 与 <c>StorageGateDecision</c> 的取舍一致。
/// </para>
/// </remarks>
public sealed class StorageUnavailablePayload
{
    /// <summary>读取失败时的状态名.</summary>
    public const string UnreadableState = "Unreadable";

    /// <summary>读取失败且可重试时的建议重试间隔（秒）.</summary>
    public const int ReadFailureRetryAfterSeconds = StorageReadFailure.RetryAfterSeconds;

    /// <summary>
    /// 初始化 <see cref="StorageUnavailablePayload"/> 类的新实例.
    /// </summary>
    /// <param name="error">给调用方看的固定文案（不含路径、不含后端名）.</param>
    /// <param name="level">错误暴露级别，与 4xx/5xx 响应体同口径（503 恒为 <c>log</c>）.</param>
    /// <param name="traceId">追踪 id，用于把响应与服务端日志对上.</param>
    /// <param name="storageReady">存储初始化是否完成.</param>
    /// <param name="storageAvailable">存储当前是否读得动.</param>
    /// <param name="storageState">状态名：<c>Initializing</c> / <c>Failed</c> / <c>Unreadable</c>.</param>
    /// <param name="storageInitSeconds">初始化已耗时（秒）；读取失败时为 null.</param>
    /// <param name="retryable">再等一会儿是否可能自己恢复；false 表示要人处理.</param>
    /// <param name="retryAfterSeconds">建议重试间隔（秒）；不可重试时为 null.</param>
    /// <param name="hint">给排障者的一句说明.</param>
    public StorageUnavailablePayload(
        string error,
        string level,
        string traceId,
        bool storageReady,
        bool storageAvailable,
        string storageState,
        double? storageInitSeconds,
        bool retryable,
        int? retryAfterSeconds,
        string hint)
    {
        this.Error = error;
        this.Level = level;
        this.TraceId = traceId;
        this.StorageReady = storageReady;
        this.StorageAvailable = storageAvailable;
        this.StorageState = storageState;
        this.StorageInitSeconds = storageInitSeconds;
        this.Retryable = retryable;
        this.RetryAfterSeconds = retryAfterSeconds;
        this.Hint = hint;
    }

    /// <summary>给调用方看的固定文案（不含路径、不含后端名）.</summary>
    public string Error { get; }

    /// <summary>错误暴露级别，与 4xx/5xx 响应体同口径（503 恒为 <c>log</c>）.</summary>
    public string Level { get; }

    /// <summary>追踪 id，用于把响应与服务端日志对上.</summary>
    public string TraceId { get; }

    /// <summary>存储初始化是否完成.</summary>
    public bool StorageReady { get; }

    /// <summary>存储当前是否读得动.</summary>
    public bool StorageAvailable { get; }

    /// <summary>状态名：<c>Initializing</c> / <c>Failed</c> / <c>Unreadable</c>.</summary>
    public string StorageState { get; }

    /// <summary>初始化已耗时（秒）；读取失败时为 null.</summary>
    public double? StorageInitSeconds { get; }

    /// <summary>再等一会儿是否可能自己恢复；false 表示要人处理（改权限、腾空间、修路径）.</summary>
    public bool Retryable { get; }

    /// <summary>建议重试间隔（秒）；不可重试时为 null，响应头也不带 <c>Retry-After</c>.</summary>
    public int? RetryAfterSeconds { get; }

    /// <summary>给排障者的一句说明.</summary>
    public string Hint { get; }

    /// <summary>
    /// 初始化阶段（未就绪）的正文.
    /// </summary>
    /// <param name="state">门控给出的状态名.</param>
    /// <param name="initSeconds">初始化已耗时（秒）；状态未知时为 null.</param>
    /// <param name="retryAfterSeconds">门控给出的建议重试间隔.</param>
    /// <param name="message">门控给出的说明文案.</param>
    /// <param name="traceId">追踪 id；空串表示取不到（字段仍存在，值为空串）.</param>
    /// <returns>正文.</returns>
    /// <remarks>
    /// 初始化会走完，所以这里恒为可重试 —— 与"读失败"不同，等下去确实会好。
    /// </remarks>
    public static StorageUnavailablePayload ForInitializing(
        string state,
        double? initSeconds,
        int retryAfterSeconds,
        string message,
        string traceId)
        => new(
            error: message,
            level: "log",
            traceId: traceId,
            storageReady: false,
            storageAvailable: false,
            storageState: state,
            storageInitSeconds: initSeconds,
            retryable: true,
            retryAfterSeconds: retryAfterSeconds,
            hint: "读端点在存储初始化期间直接答 503，不再排队等初始化锁；/status、/health、/ready 随时可答。");

    /// <summary>
    /// 初始化完成但读取失败的正文；可重试性由 <see cref="StorageFailureClassifier"/> 判定.
    /// </summary>
    /// <param name="traceId">追踪 id；空串表示取不到.</param>
    /// <param name="exception">触发降级的异常；为 null 时按可重试处理（保守：宁可让调用方多试一次）.</param>
    /// <returns>正文.</returns>
    public static StorageUnavailablePayload ForReadFailure(string? traceId, Exception? exception = null)
    {
        var retryable = exception == null || StorageFailureClassifier.IsRetryable(exception);
        var error = exception == null
            ? StorageReadFailure.Note
            : StorageFailureClassifier.Describe(exception);

        return new(
            error: error,
            level: "log",
            traceId: string.IsNullOrWhiteSpace(traceId) ? string.Empty : traceId.Trim(),
            storageReady: true,
            storageAvailable: false,
            storageState: UnreadableState,
            storageInitSeconds: null,
            retryable: retryable,
            retryAfterSeconds: retryable ? ReadFailureRetryAfterSeconds : (int?)null,
            hint: retryable
                ? "初始化已完成但读不动（后端超时/连接中断）：过一会儿可能自己好，面板按 Retry-After 重试即可；持续失败请看 traceId 对应的日志。"
                : "初始化已完成但读不动（权限/路径/容量）：同一配置下重试不会恢复，请先处理存储本身（目录权限、磁盘空间、路径长度），再回来看；traceId 对应的日志里有原始异常。");
    }
}
