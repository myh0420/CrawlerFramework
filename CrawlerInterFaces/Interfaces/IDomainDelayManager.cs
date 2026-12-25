// CrawlerInterFaces/Interfaces/IDomainDelayManager.cs

using System;
using System.Threading.Tasks;
using CrawlerFramework.CrawlerInterFaces.Models;

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    /// <summary>
    /// 域名延迟管理接口
    /// </summary>
    public interface IDomainDelayManager
    {
        /// <summary>
        /// 检查是否可以处理指定域名的请求
        /// </summary>
        Task<bool> CanProcessAsync(string domain);

        /// <summary>
        /// 检查是否可以处理指定域名和请求类型的请求
        /// </summary>
        Task<bool> CanProcessAsync(string domain, string requestType);

        /// <summary>
        /// 记录域名访问时间
        /// </summary>
        Task RecordAccessAsync(string domain);

        /// <summary>
        /// 距该域名下次可发请求还剩多久（冷却已结束返回 <see cref="TimeSpan.Zero"/>），
        /// 供调度器把被挡下的请求精确投递到冷却结束时，而不是固定轮询。
        /// </summary>
        /// <param name="domain">域名</param>
        /// <param name="requestType">请求类型</param>
        /// <returns>剩余冷却时间</returns>
        TimeSpan GetRemainingDelay(string domain, string requestType);

        /// <summary>
        /// 记录域名和请求类型的访问时间
        /// </summary>
        Task RecordAccessAsync(string domain, string requestType);

        /// <summary>
        /// 记录"请求真的要发出去了"：间隔基准从这一刻起算
        /// </summary>
        /// <remarks>
        /// 与 <see cref="RecordAccessAsync(string,string)"/> 的区别：那个记的是**放行时刻**（出队拿到许可），
        /// 这个记的是**真实发出时刻**。两者之间还夹着 robots 检查（首次会实打实下载一次 /robots.txt）、
        /// 反爬检查与地址校验，站点看到的间隔是发出间隔，只按放行时刻算会让实际间隔偏小。
        /// 未实现该语义的实现可以什么都不做，行为退回"按放行时刻计时"。
        /// </remarks>
        /// <param name="domain">域名</param>
        /// <param name="requestType">请求类型</param>
        /// <returns>异步任务</returns>
        Task RecordDispatchAsync(string domain, string requestType);

        /// <summary>
        /// 设置域名延迟
        /// </summary>
        void SetDelay(string domain, TimeSpan delay);

        /// <summary>
        /// 设置域名特定请求类型的延迟
        /// </summary>
        void SetDelay(string domain, string requestType, TimeSpan delay);

        /// <summary>
        /// 动态增加域名延迟
        /// </summary>
        void IncreaseDelay(string domain);

        /// <summary>
        /// 动态减少域名延迟（恢复）
        /// </summary>
        void DecreaseDelay(string domain);

        /// <summary>
        /// 设置域名的最大并发数
        /// </summary>
        void SetMaxConcurrency(string domain, int maxConcurrency);

        /// <summary>
        /// 设置默认每域名并发上限（只影响没有单独设置过的域名）
        /// </summary>
        /// <param name="maxConcurrency">上限，小于等于 0 时按 1 处理</param>
        void SetDefaultMaxConcurrency(int maxConcurrency);

        /// <summary>
        /// 按本轮配置设置默认请求间隔（只收紧不放松）
        /// </summary>
        /// <param name="requested">请求体里的 requestDelay；小于等于 0 表示"没填"，沿用现值</param>
        /// <returns>实际生效的默认间隔</returns>
        TimeSpan SetDefaultRequestDelay(TimeSpan requested);

        /// <summary>
        /// 尝试获取域名的并发许可
        /// </summary>
        /// <returns>是否获取到许可</returns>
        Task<bool> TryAcquireConcurrencyPermitAsync(string domain);

        /// <summary>
        /// 释放域名的并发许可
        /// </summary>
        void ReleaseConcurrencyPermit(string domain);

        /// <summary>
        /// 获取域名当前的并发数
        /// </summary>
        int GetCurrentConcurrency(string domain);

        /// <summary>
        /// 上报一次封禁（429 / 反爬拦截），整段冷却该域名，连续命中时冷却时长按倍数增长
        /// </summary>
        /// <param name="domain">域名</param>
        /// <param name="minCooldown">
        /// 站点在 <c>Retry-After</c> 里要求的等待时长；作为冷却下限，与配置算出的时长取较大者.
        /// 不传则完全按配置算（旧行为）。
        /// </param>
        /// <returns>本次冷却的结算结果，用于说明时长来自配置还是站点，以及是否被上限压住.</returns>
        BlockCooldownOutcome ReportBlock(string domain, TimeSpan? minCooldown = null);

        /// <summary>
        /// 上报一次成功请求，累计到阈值后把冷却等级降一级
        /// </summary>
        /// <param name="domain">域名</param>
        void ReportSuccess(string domain);

        /// <summary>
        /// 该域名因封禁剩余多久才能再发请求（未处于封禁冷却返回 <see cref="TimeSpan.Zero"/>）
        /// </summary>
        /// <param name="domain">域名</param>
        /// <returns>剩余封禁冷却时间</returns>
        TimeSpan GetBlockCooldown(string domain);
    }
}