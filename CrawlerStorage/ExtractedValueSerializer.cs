// <copyright file="ExtractedValueSerializer.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerStorage
{
    using System;
    using System.Globalization;
    using Newtonsoft.Json;

    /// <summary>
    /// 把提取值转成可入库的文本：标量按原样，复杂对象存 JSON.
    /// </summary>
    /// <remarks>
    /// 以前各存储后端都写 <c>data.Value?.ToString()</c>，<c>List&lt;Dictionary&lt;string, object&gt;&gt;</c>
    /// 只会存成 <c>System.Collections.Generic.List`1[System.Collections.Generic.Dictionary`2[System.String,System.Object]]</c>，
    /// 接口捕获、结构化字段落库后全部变成类型名。<c>apiResponses</c> 尤其致命：索引重建读不到 JSON，
    /// 跨页检索直接空。序列化规则必须只有一份，否则又会只修好一个后端.
    /// </remarks>
    internal static class ExtractedValueSerializer
    {
        /// <summary>
        /// 序列化一个提取值.
        /// </summary>
        /// <param name="value">提取值.</param>
        /// <returns>入库文本；null 返回空字符串.</returns>
        internal static string Serialize(object? value)
        {
            return value switch
            {
                null => string.Empty,
                string text => text,
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => JsonConvert.SerializeObject(value),
            };
        }
    }
}