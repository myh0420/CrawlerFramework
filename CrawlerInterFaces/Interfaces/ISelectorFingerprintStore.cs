// CrawlerInterFaces/Interfaces/ISelectorFingerprintStore.cs

using CrawlerFramework.CrawlerEntity.Models;

namespace CrawlerFramework.CrawlerInterFaces.Interfaces;

/// <summary>
/// 元素指纹存储：记录每个站点每个字段上次成功定位的结构特征.
/// </summary>
public interface ISelectorFingerprintStore
{
    /// <summary>
    /// 读取指纹.
    /// </summary>
    /// <param name="host">站点 Host.</param>
    /// <param name="rule">规则名.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>指纹；没有记录时返回 null.</returns>
    Task<SelectorFingerprint?> GetAsync(string host, string rule, CancellationToken cancellationToken = default);

    /// <summary>
    /// 写入或更新指纹.
    /// </summary>
    /// <param name="fingerprint">指纹.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>异步任务.</returns>
    Task SaveAsync(SelectorFingerprint fingerprint, CancellationToken cancellationToken = default);
}