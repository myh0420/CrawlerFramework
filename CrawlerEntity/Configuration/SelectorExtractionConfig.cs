// CrawlerEntity/Configuration/SelectorExtractionConfig.cs

namespace CrawlerFramework.CrawlerEntity.Configuration;

/// <summary>
/// 字段抽取规则配置：按站点配置 XPath，站点改版后靠元素指纹自愈.
/// </summary>
/// <remarks>
/// 平台自带的链接 / 元数据 / 正文提取器是固定规则，没法回答"这个站点的价格在哪"。
/// 这一层补两个能力：按 XPath 抽取指定字段；XPath 失效时用上次成功定位的元素指纹重找。
/// </remarks>
public class SelectorExtractionConfig
{
    /// <summary>
    /// 是否启用字段抽取（默认关闭，避免无规则时白跑一遍 DOM）.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// XPath 失效时是否允许自适应重定位.
    /// </summary>
    public bool Adaptive { get; set; } = true;

    /// <summary>
    /// 自适应命中的最低相似度（0~1）.
    /// </summary>
    public double MinScore { get; set; } = 0.55;

    /// <summary>
    /// 指纹文件路径；相对路径按程序目录解析.
    /// </summary>
    public string FingerprintPath { get; set; } = "metadata/selector_fingerprints.json";

    /// <summary>
    /// 指纹文件最多保留多少条（超出时淘汰最久未更新的）.
    /// </summary>
    public int MaxFingerprints { get; set; } = 5000;

    /// <summary>
    /// 字段规则.
    /// </summary>
    public List<SelectorFieldRule> Rules { get; set; } = [];
}

/// <summary>
/// 单个字段的抽取规则.
/// </summary>
public class SelectorFieldRule
{
    /// <summary>
    /// 字段名，作为 ExtractedData 的键.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// XPath 表达式.
    /// </summary>
    public string XPath { get; set; } = string.Empty;

    /// <summary>
    /// 取节点属性而不是文本（如 href / src / content）；为空取 InnerText.
    /// </summary>
    public string? Attribute { get; set; }

    /// <summary>
    /// 是否取全部匹配节点；为 false 时只取第一个.
    /// </summary>
    public bool Multiple { get; set; }
}
