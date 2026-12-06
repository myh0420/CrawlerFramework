// CrawlerInterFaces/Interfaces/IDomainDelayManager.cs

using System;
using System.Threading.Tasks;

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
        void ReportBlock(string domain);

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