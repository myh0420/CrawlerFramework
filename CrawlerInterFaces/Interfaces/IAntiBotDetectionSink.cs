// CrawlerInterFaces/Interfaces/IAntiBotDetectionSink.cs
namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 本轮的反爬检测设置.
/// </summary>
/// <param name="Enabled">
/// 是否在校验成功后跑一遍反爬检测；<c>null</c> = 请求体没表态，沿用配置（DI 那份 appsettings）.
/// </param>
/// <remarks>
/// 可空是刻意的：<c>EnableAntiBotDetection</c> 原来是 <c>bool</c> 默认 <c>false</c>，
/// 而 appsettings 的 <c>AntiBot:EnableDetection</c> 可能配着 <c>true</c>。
/// 若把请求体的缺省 <c>false</c> 当成"关掉"，一次只写 <c>seedUrls</c> 的 start 就会把运维配好的
/// 反爬检测静默关掉，日志里还看不出是默认值干的 —— 与 <c>enableJavascript</c> /
/// <c>proxySettings.enabled</c> 同一个理由：默认值不能替用户做降低能力的决定。
/// </remarks>
public sealed record RunAntiBotOptions(bool? Enabled = null);

/// <summary>
/// 接收本轮反爬检测设置的接口.
/// </summary>
/// <remarks>
/// <para>
/// 为什么要有这个接口：下载器构造函数把整份 <c>AdvancedCrawlConfiguration</c> 存成 <c>this.config</c>，
/// 检测的判据写的是 <c>if (this.antiBotService != null &amp;&amp; this.config.EnableAntiBotDetection)</c>。
/// 那份 config 是 DI 启动时装配的（来源是 appsettings 的 <c>AntiBot:EnableDetection</c>），
/// <c>control/start</c> 请求体换进来的值到不了这里 —— 于是"这一轮我想开/关反爬检测"完全无效。
/// </para>
/// <para>
/// 两个方向都要能用：关掉是为了在已知站点上省一次无谓检测（检测要读全文、跑七种检测器），
/// 打开是为了在反爬站点上把"看起来成功其实是被拦的页面"识别出来，别当成正常正文入库。
/// </para>
/// </remarks>
public interface IAntiBotDetectionSink
{
    /// <summary>
    /// 应用本轮反爬检测设置.
    /// </summary>
    /// <param name="options">本轮设置.</param>
    void ApplyAntiBotDetection(RunAntiBotOptions options);
}
