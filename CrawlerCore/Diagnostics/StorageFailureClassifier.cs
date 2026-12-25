using System.Data.Common;

namespace CrawlerFramework.CrawlerCore.Diagnostics;

/// <summary>
/// 一条存储故障的三种性质：过一会儿可能好、同一配置下不会好、不是存储的问题.
/// </summary>
public enum StorageFailureKind
{
    /// <summary>瞬时故障：句柄被占、网络盘抖动、后端超时、数据库断连。重试有意义.</summary>
    Transient,

    /// <summary>确定性故障：权限、路径不存在、路径过长、平台不支持、磁盘满。同一配置下重试不会改变结果，要人处理.</summary>
    Deterministic,

    /// <summary>不是存储故障：空引用、参数非法这类是代码缺陷，不能被降级掩盖.</summary>
    Defect,
}

/// <summary>
/// 存储故障的唯一判定表：读侧的 503 降级与写侧的重投判定都从这里取结论.
/// </summary>
/// <remarks>
/// <para>
/// 第 78 项之前有<b>两张互相矛盾的判定表</b>：
/// </para>
/// <list type="table">
/// <item>
/// <term>写侧 <c>StorageFailurePolicy.IsRetryable</c>（第 73 项）</term>
/// <description>权限被拒、目录不存在、路径过长为 false —— "重试不会改变结论"。</description>
/// </item>
/// <item>
/// <term>读侧 <c>StorageReadFailure.IsReadFailure</c>（第 74 项）</term>
/// <description>同样这几类为 true，降级成 503 + <c>Retry-After: 5</c>，文案写"磁盘/权限类故障，稍后重试"。</description>
/// </item>
/// </list>
/// <para>
/// 结果是同一个"目录被拒写"的现场，写侧告诉调度器"别试了、进死信"，读侧却告诉面板"5 秒后再来"。
/// 面板照做，每 5 秒重来一次，永远等不到 —— 这正是项目主线"让界面上的数不撒谎"要掐掉的那类话。
/// </para>
/// <para>
/// 另一处缺口：读侧只认 <see cref="IOException"/> 一族。项目里 <c>MySQLStorage</c> / <c>MongoDBStorage</c>
/// 的读方法直接跑查询，断连抛的是 <see cref="DbException"/>（MySQL 驱动是 <c>MySqlException</c>），
/// 不在白名单里，于是数据库断连时 <c>/statistics</c>、<c>/urls</c> 仍答 500 ——
/// 500 的语义是"服务端代码有 bug"，会把排障方向带偏。
/// </para>
/// <para>
/// 现在只有这一张表：<see cref="StorageFailureKind.Transient"/> 可重试，
/// <see cref="StorageFailureKind.Deterministic"/> 要人处理，
/// <see cref="StorageFailureKind.Defect"/> 老实报 500。两个消费方各自只取自己关心的那一档。
/// </para>
/// </remarks>
public static class StorageFailureClassifier
{
    /// <summary>
    /// Windows 的 ERROR_DISK_FULL（0x70）。磁盘满不是"等一会儿就好"，属确定性故障.
    /// </summary>
    public const int ErrorDiskFull = unchecked((int)0x80070070);

    /// <summary>
    /// 判定一条存储异常的性质.
    /// </summary>
    /// <param name="exception">存储层抛出的异常.</param>
    /// <returns>故障性质.</returns>
    public static StorageFailureKind Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // 数据库断连、锁等待超时、连接池耗尽：驱动一律抛 DbException / 其子类。
        // 这类一定等一会儿可能好，必须留重试机会；放在最前面，避免被后面的 IOException 分支漏掉。
        if (exception is DbException)
        {
            return StorageFailureKind.Transient;
        }

        return exception switch
        {
            // 确定性：同一份配置下重试结论不变，需要人改权限/路径/环境
            UnauthorizedAccessException => StorageFailureKind.Deterministic,
            DirectoryNotFoundException => StorageFailureKind.Deterministic,
            PathTooLongException => StorageFailureKind.Deterministic,
            NotSupportedException => StorageFailureKind.Deterministic,

            // 磁盘满：等一会儿也不会好（要人清理）
            IOException io when io.HResult == ErrorDiskFull => StorageFailureKind.Deterministic,

            // 瞬时 I/O：句柄被占、网络盘抖动、管道断开
            IOException => StorageFailureKind.Transient,

            // 后端超时（SQLite 锁等待、远程库超时）
            TimeoutException => StorageFailureKind.Transient,

            // 其余一律视为代码缺陷：空引用、参数非法、索引越界。
            // 这类若被当成"存储暂时不可用"，排障者会去查磁盘，而真相在代码里。
            _ => StorageFailureKind.Defect,
        };
    }

    /// <summary>
    /// 这条异常是否属于"存储暂时/确定不可读"，可以降级成 503 而不是 500.
    /// </summary>
    /// <param name="exception">读端点抛出的异常.</param>
    /// <returns>true 表示是存储故障（<see cref="StorageFailureKind.Defect"/> 之外的两档）.</returns>
    public static bool IsStorageFault(Exception exception)
        => Classify(exception) != StorageFailureKind.Defect;

    /// <summary>
    /// 这条存储故障是否值得重试（过一会儿可能自己好）.
    /// </summary>
    /// <param name="exception">存储层抛出的异常.</param>
    /// <returns>true 表示 <see cref="StorageFailureKind.Transient"/>.</returns>
    public static bool IsRetryable(Exception exception)
        => Classify(exception) == StorageFailureKind.Transient;

    /// <summary>
    /// 给排障者看的故障性质说明（不含路径、不含后端名）.
    /// </summary>
    /// <param name="exception">存储层抛出的异常.</param>
    /// <returns>一句可直接放进 503 正文的说明.</returns>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return Classify(exception) switch
        {
            StorageFailureKind.Transient => "存储读取暂不可用（后端超时/连接中断）：过一会儿可能自己好，按 Retry-After 重试即可",
            StorageFailureKind.Deterministic => "存储读取失败（权限/路径/容量）：同一配置下重试不会恢复，需要人工处理后再试",
            _ => "存储读取失败，但不是存储本身的问题（疑似代码缺陷），已按 500 上报",
        };
    }
}
