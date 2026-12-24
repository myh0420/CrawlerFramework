namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 可以由引擎在启动时下发"本轮请求超时"的下载器.
/// </summary>
/// <remarks>
/// <para>
/// 请求体里的 <c>timeoutSeconds</c> 一直是死配置：真正生效的是 DI 构造 <c>HttpClient</c> 时读的
/// <c>appsettings.json</c> 值，而 <see cref="System.Net.Http.HttpClient"/> 的 <c>Timeout</c>
/// 在发出第一个请求之后就不能再改（改了直接抛 <see cref="System.InvalidOperationException"/>）。
/// 所以想在每轮 start 时换超时，只能在下载器内部给每次请求套一个自己的取消预算。
/// </para>
/// <para>
/// 这个预算只能"更早"生效：客户端自身的 timeout 仍在兜底，两个都到点的时候先到点的赢。
/// 请求体把超时调大并不会真的越过客户端的值——这一点必须写在日志和文档里，而不是让人以为生效了。
/// </para>
/// </remarks>
public interface IRequestTimeoutSink
{
    /// <summary>
    /// Gets or sets 单次请求的响应头等待预算；<see cref="System.TimeSpan.Zero"/> 表示不额外设限.
    /// </summary>
    System.TimeSpan RequestTimeout { get; set; }
}
