// CrawlerInterFaces/Interfaces/IHeadlessRenderSink.cs
namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

using CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 一轮运行的无头渲染设置.
/// </summary>
/// <param name="Enabled">是否允许浏览器兜底：<c>null</c> = 请求体没表态，沿用当前；<c>false</c> = 本轮禁止渲染；<c>true</c> = 允许。</param>
/// <param name="WaitForSelectors">渲染时必须在页面上等到的 CSS 选择器；空表示只等网络静默。</param>
/// <param name="TimeoutSeconds">渲染的墙钟上限（秒）；小于等于 0 表示沿用配置里的值。</param>
/// <remarks>
/// <see cref="Enabled"/> 用可空类型是为了区分"请求体没写这个字段"与"明确写了 false"：
/// 前者不该改动运维在 appsettings 里配好的渲染策略，后者必须真的关掉。
/// 这一点与第 62 项 <c>proxySettings.enabled</c> 同一个理由——默认值不能替用户做"降低能力"的决定。
/// </remarks>
public sealed record RunHeadlessOptions(bool? Enabled, IReadOnlyList<string> WaitForSelectors, int TimeoutSeconds);

/// <summary>
/// 能接受"按轮下发"的无头渲染设置的下载器.
/// </summary>
/// <remarks>
/// 为什么要有这个接口：<c>enableJavascript</c> / <c>javascriptWaitForSelectors</c> /
/// <c>javascriptTimeoutSeconds</c> 三个字段以前只存在于请求体与审计表的 Ignored 里，
/// 改请求体不生效；真正决定渲染行为的是 DI 启动时那份 <see cref="HeadlessOptions"/>。
/// 引擎拿到的是装饰器 <c>HeadlessFallbackDownloader</c>，所以装饰器与真正的
/// <c>HeadlessDownloader</c> 都要实现并转发，否则设置停在壳那层。
/// </remarks>
public interface IHeadlessRenderSink
{
    /// <summary>
    /// 应用本轮渲染设置.
    /// </summary>
    /// <param name="options">本轮设置.</param>
    void ApplyHeadlessOptions(RunHeadlessOptions options);
}
