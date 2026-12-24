// CrawlerInterFaces/Interfaces/IFollowRedirectSink.cs
namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 可以由引擎在启动时下发"本轮是否跟随重定向"的下载器.
/// </summary>
/// <remarks>
/// 存在的理由和 <see cref="IRobotsPolicySink"/> / <see cref="IRequestTimeoutSink"/> 一样：
/// 引擎拿到的 <see cref="IDownloader"/> 可能是装饰器，配置必须一路传到真正发请求的那一层。
/// 关闭跟随之后，3xx 必须作为"确定的失败"上报（带 ErrorType=Redirect 与 Location），
/// 而不是落进通用失败里被重试三轮——重试同一个 302 结果不会变。
/// </remarks>
public interface IFollowRedirectSink
{
    /// <summary>
    /// Gets or sets a value indicating whether 本轮是否跟随 3xx 重定向.
    /// </summary>
    bool FollowRedirects { get; set; }
}
