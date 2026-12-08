// <copyright file="UntrustedReferenceSetReason.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Enums
{
    /// <summary>
    /// 引用集不可信的原因：决定中止后该给人哪种修法.
    /// </summary>
    public enum UntrustedReferenceSetReason
    {
        /// <summary>存储里没有任何记录引用内容块，但磁盘上有文件.</summary>
        Empty = 0,

        /// <summary>有记录读不出来，引用集可能是残缺的.</summary>
        PartialRead = 1,
    }
}