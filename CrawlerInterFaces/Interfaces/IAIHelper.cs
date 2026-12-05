// CrawlerInterFaces/Interfaces/IAIHelper.cs
using System.Threading.Tasks;
using HtmlAgilityPack;

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    /// <summary>
    /// AI辅助功能接口
    /// </summary>
    public interface IAIHelper : ICrawlerComponent
    {
        /// <summary>
        /// 异步提取网页主要内容
        /// </summary>
        /// <param name="htmlContent">HTML内容</param>
        /// <param name="url">网页URL</param>
        /// <returns>提取的主要内容</returns>
        Task<string> ExtractMainContentAsync(string htmlContent, string url = "");

        /// <summary>
        /// 直接从已解析的 DOM 提取主要内容（不再序列化后重新解析）
        /// </summary>
        /// <param name="document">已解析的 HTML 文档</param>
        /// <param name="url">网页URL（可选）</param>
        /// <returns>提取的主要内容</returns>
        Task<string> ExtractMainContentAsync(HtmlDocument document, string url = "");

        /// <summary>
        /// 异步根据提示提取特定信息
        /// </summary>
        /// <param name="htmlContent">HTML内容</param>
        /// <param name="prompt">提取提示</param>
        /// <param name="url">网页URL（可选）</param>
        /// <returns>提取的信息</returns>
        Task<string> ExtractWithPromptAsync(string htmlContent, string prompt, string url = "");

        /// <summary>
        /// 异步分析网页结构
        /// </summary>
        /// <param name="htmlContent">HTML内容</param>
        /// <param name="url">网页URL（可选）</param>
        /// <returns>网页结构分析结果</returns>
        Task<string> AnalyzeStructureAsync(string htmlContent, string url = "");

        /// <summary>
        /// 直接从已解析的 DOM 分析网页结构（不再序列化后重新解析）
        /// </summary>
        /// <param name="document">已解析的 HTML 文档</param>
        /// <param name="url">网页URL（可选）</param>
        /// <returns>网页结构分析结果</returns>
        Task<string> AnalyzeStructureAsync(HtmlDocument document, string url = "");

        /// <summary>
        /// 检查AI服务是否可用
        /// </summary>
        /// <returns>是否可用</returns>
        Task<bool> IsAvailableAsync();
    }
}