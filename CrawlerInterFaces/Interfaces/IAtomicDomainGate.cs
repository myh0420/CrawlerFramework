// <copyright file="IAtomicDomainGate.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerInterFaces.Interfaces
{
    using System;

    /// <summary>
    /// 域名门控判定结果.
    /// </summary>
    /// <param name="Granted">是否放行.</param>
    /// <param name="Remaining">被拒绝时距下次可发请求还剩多久.</param>
    public readonly record struct DomainGateDecision(bool Granted, TimeSpan Remaining);

    /// <summary>
    /// 原子域名门控：把“查冷却 + 记录访问”合成一步，避免多工作线程同时判空后一起打出去.
    /// </summary>
    /// <remarks>
    /// 只做 CanProcessAsync + RecordAccessAsync 两步调用时，两个 await 之间没有互斥，
    /// 多个工作线程会同时读到旧的上次访问时间而全部放行，实际速率能超出配置值 1.5~2 倍。
    /// </remarks>
    public interface IAtomicDomainGate
    {
        /// <summary>
        /// 尝试占用该域名本次请求名额；成功时已同步记录访问时间.
        /// </summary>
        /// <param name="domain">域名.</param>
        /// <param name="requestType">请求类型.</param>
        /// <returns>判定结果.</returns>
        DomainGateDecision TryReserveSlot(string domain, string requestType);
    }
}