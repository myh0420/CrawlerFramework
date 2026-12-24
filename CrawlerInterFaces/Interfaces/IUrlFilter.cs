// CrawlerInterFaces/Interfaces/IUrlFilter.cs
namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    /// <summary>
    /// URL过滤器接口
    /// </summary>
    public interface IUrlFilter
    {
        /// <summary>
        /// 检查URL是否允许爬取
        /// </summary>
        bool IsAllowed(string url);

        /// <summary>
        /// 添加允许的域名
        /// </summary>
        void AddAllowedDomain(string domain);

        /// <summary>
        /// 添加阻止的模式
        /// </summary>
        void AddBlockedPattern(string pattern);

        /// <summary>
        /// 一次性重置域名白名单与路径黑名单（先清空再载入）
        /// </summary>
        /// <param name="allowedDomains">允许的域名列表.</param>
        /// <param name="blockedPatterns">阻止的正则模式列表.</param>
        void LoadDomainsConfig(string[] allowedDomains, string[] blockedPatterns);
    }
}

