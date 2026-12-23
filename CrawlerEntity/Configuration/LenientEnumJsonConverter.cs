// <copyright file="LenientEnumJsonConverter.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration;

using System;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// 宽松枚举转换器：读的时候同时接受 <c>"roundRobin"</c> 与 <c>0</c>，写的时候保持数字.
/// </summary>
/// <remarks>
/// <para>
/// 起因是一个真实故障：<c>crawlerConfig:Proxy:rotationStrategy</c> 在 appsettings.json 里写成
/// <c>"roundRobin"</c>（读起来最自然、README 也是这么写的），但 <see cref="JsonSerializer"/> 对
/// 没有转换器的枚举只认数字，于是整份配置文件反序列化抛异常 →
/// <c>JsonConfigService</c> 退回默认值 → <c>GET /api/config</c> 回的是
/// <c>enabled=false, proxyUrls=[]</c>，而文件里明明配着代理；再点一次保存就把默认值写回文件，
/// 代理配置被悄悄抹掉。一个字段的大小写，代价是整份配置。
/// </para>
/// <para>
/// 写仍然输出数字：<c>GET /api/config</c> 的契约是数字，前端下拉框按数字取，不能顺手改掉。
/// 读不认识的值降级成默认成员，和 <c>ProxyOptionsBinder</c> 的读取口径一致——
/// 配置写错应该是"退回默认并继续跑"，不是"整个进程读不到配置"。
/// </para>
/// </remarks>
/// <typeparam name="TEnum">枚举类型.</typeparam>
public sealed class LenientEnumJsonConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    /// <inheritdoc/>
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                var raw = reader.GetString();
                return Enum.TryParse<TEnum>(raw, ignoreCase: true, out var parsed) && !IsNumericString(raw)
                    ? parsed
                    : default;

            case JsonTokenType.Number:
                return reader.TryGetInt32(out var number) && Enum.IsDefined(typeof(TEnum), number)
                    ? (TEnum)Enum.ToObject(typeof(TEnum), number)
                    : default;

            case JsonTokenType.Null:
                return default;

            default:
                return default;
        }
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// <c>Enum.TryParse</c> 会把 "3" 这种纯数字字符串也解析成功，这里排除掉，
    /// 免得越界数字被当成"合法名字".
    /// </summary>
    /// <param name="raw">原始字符串.</param>
    /// <returns>是否为纯数字字符串.</returns>
    private static bool IsNumericString(string? raw)
    {
        return !string.IsNullOrEmpty(raw) && int.TryParse(raw, out _);
    }
}
