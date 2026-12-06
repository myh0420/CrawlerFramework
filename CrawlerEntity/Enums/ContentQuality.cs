// CrawlerEntity/Enums/ContentQuality.cs
namespace CrawlerFramework.CrawlerEntity.Enums;

/// <summary>
/// 内容质量。
/// </summary>
public enum ContentQuality
{
    /// <summary>
    /// 正常：拿到的就是服务端渲染出来的正文。
    /// </summary>
    Normal = 0,

    /// <summary>
    /// 只有空壳：命中了 JS 渲染判定（内容过短/空根节点/明确提示需启用 JS），
    /// 但兜底渲染没成功，也没有抓到后台接口数据。页面本身 HTTP 200，内容却不可用。
    /// </summary>
    ShellOnly = 1,
}