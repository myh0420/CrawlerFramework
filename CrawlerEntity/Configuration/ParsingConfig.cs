// CrawlerEntity/Configuration/ParsingConfig.cs

namespace CrawlerFramework.CrawlerEntity.Configuration;

using System.Text.Json.Serialization;

/// <summary>
/// 解析配置节：目前只有字段抽取规则.
/// </summary>
/// <remarks>
/// <para>
/// 这一节以前没有建模进 <see cref="CrawlerConfigSection"/>，于是 <c>/api/config</c> 拿不到它、
/// 配置页也没法编辑：想配一条 CSS 规则只能去手改 appsettings.json，
/// "会复制粘贴就能配"这件事在界面上差最后一步。
/// </para>
/// <para>
/// 加进来的同时必须防一件事：老调用方（只发七节的页面、脚本）POST 时不会带 Parsing，
/// 若按默认值写回就会把已有规则清空。写入路径按"body 里有没有这个键"决定是否补齐当前值，
/// 见 <c>ConfigController.UpdateConfig</c>。
/// </para>
/// </remarks>
public class ParsingConfig
{
    /// <summary>
    /// Gets or sets 字段抽取规则（CSS / XPath）.
    /// </summary>
    [JsonPropertyName("SelectorExtraction")]
    public SelectorExtractionConfig SelectorExtraction { get; set; } = new ();
}
