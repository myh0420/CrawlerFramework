// CrawlerEntity/Models/SelectorFingerprint.cs

namespace CrawlerFramework.CrawlerEntity.Models;

/// <summary>
/// 一次成功定位的元素指纹，用于选择器失效后的重定位.
/// </summary>
/// <remarks>
/// 只记结构特征，不存 HTML：标签、id、class 词、祖先标签链、同级序号、文本前缀。
/// 站点改版通常只动其中一两项，靠加权相似度仍能认出同一个节点。
/// </remarks>
public class SelectorFingerprint
{
    /// <summary>
    /// 所属站点（Host）.
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>
    /// 规则名.
    /// </summary>
    public string Rule { get; set; } = string.Empty;

    /// <summary>
    /// 标签名.
    /// </summary>
    public string Tag { get; set; } = string.Empty;

    /// <summary>
    /// 元素 id；无则为空.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>
    /// class 词集合.
    /// </summary>
    public List<string> ClassTokens { get; set; } = [];

    /// <summary>
    /// 祖先标签链（自根到父节点，最多保留最近 4 层）.
    /// </summary>
    public List<string> AncestorTags { get; set; } = [];

    /// <summary>
    /// 在同一父节点下的序号.
    /// </summary>
    public int SiblingIndex { get; set; }

    /// <summary>
    /// 归一化后的文本前缀（最多 120 字符）.
    /// </summary>
    public string TextPrefix { get; set; } = string.Empty;

    /// <summary>
    /// 上次成功定位时的绝对 XPath，下次先试它.
    /// </summary>
    public string LastGoodXPath { get; set; } = string.Empty;

    /// <summary>
    /// 更新时间（UTC）.
    /// </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// 累计成功命中次数.
    /// </summary>
    public int Hits { get; set; }

    /// <summary>
    /// 累计自适应命中次数.
    /// </summary>
    public int AdaptiveHits { get; set; }
}