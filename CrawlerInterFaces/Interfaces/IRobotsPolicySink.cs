namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 可以由引擎在启动时下发"要不要遵守 robots.txt"的下载器.
/// </summary>
/// <remarks>
/// <para>
/// 下载器从 DI 拿到的是一份自建的 <c>AdvancedCrawlConfiguration</c>（类型默认值），
/// 而 <c>POST /api/Monitor/control/start</c> 的请求体是另一份配置：两份互不相通。
/// 于是"请求体里写 respectRobotsTxt=false"只对引擎生效，下载器仍然按默认 true 去抓 robots.txt，
/// 每个域名白打一次直连请求，配置看着是关的、行为是开的。
/// </para>
/// <para>
/// 用一个只有单个开关的小接口把这件事说清楚，比让 CrawlerCore 反向引用下载层干净。
/// </para>
/// </remarks>
public interface IRobotsPolicySink
{
    /// <summary>
    /// Gets or sets a value indicating whether 请求前是否要按 robots.txt 校验.
    /// </summary>
    bool RespectRobotsTxt { get; set; }
}
