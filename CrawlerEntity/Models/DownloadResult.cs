using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace  CrawlerFramework.CrawlerEntity.Models;

using CrawlerFramework.CrawlerEntity.Enums;

/// <summary>
/// 下载结果
/// </summary>
public class DownloadResult
{
    /// <summary>
    /// 下载URL
    /// </summary>
    public string Url { get; set; } = string.Empty;
    /// <summary>
    /// 跟随重定向后实际落地的地址.
    /// </summary>
    /// <remarks>
    /// 为空表示"这一步没有响应"（robots 拒绝、429、重试耗尽）或"没有发生重定向"。
    /// 消费方取解析基准时按 <c>string.IsNullOrEmpty(FinalUrl) ? Url : FinalUrl</c> 判断，
    /// 不要假定它一定有值。
    /// <para>以前只有下载器内部算出这个值、只写进 trace 属性，结果模型里没有，
    /// 于是页面从 <c>/a</c> 302 到 <c>/b/</c> 之后，相对链接仍然按 <c>/a</c> 拼——
    /// 内链会指向不存在的地址，而且没有任何日志提示。</para>
    /// </remarks>
    public string FinalUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets 取解析基准时应使用的地址：有最终地址用最终地址，否则退回请求地址.
    /// </summary>
    /// <remarks>
    /// 这是"相对链接该怎么拼"的唯一判定点。各提取器、选择器指纹、AI 上下文都走它，
    /// 免得每处各写一遍 <c>string.IsNullOrEmpty(FinalUrl) ? Url : FinalUrl</c> 再各自漏一个。
    /// <para>加 <see cref="JsonIgnoreAttribute"/> 是刻意的：它由另外两个属性算出，
    /// 序列化出去只会让 <c>/statistics</c> 的结果多一个恒等冗余键，主键形状没必要变。</para>
    /// </remarks>
    [JsonIgnore]
    public string EffectiveUrl => string.IsNullOrEmpty(this.FinalUrl) ? this.Url : this.FinalUrl;

    /// <summary>
    /// 下载内容
    /// </summary>
    public string Content { get; set; } = string.Empty;
    /// <summary>
    /// 原始数据。只有小体积文本内容放这里；大文件和二进制内容落盘，见 <see cref="ContentFile"/>。
    /// </summary>
    public byte[] RawData { get; set; } = [];
    /// <summary>
    /// 内容块相对路径（相对 blobs 根目录）。非空时正文以文件为准，<see cref="RawData"/> 为空。
    /// </summary>
    public string ContentFile { get; set; } = string.Empty;
    /// <summary>
    /// 内容块 SHA-256（小写十六进制），可用来校验文件是否被改动。
    /// </summary>
    public string ContentSha256 { get; set; } = string.Empty;
    /// <summary>
    /// 正文实际字节数（下载完整或截断后的长度）。
    /// </summary>
    public long ContentLength { get; set; }
    /// <summary>
    /// 是否因超过上限被截断。
    /// </summary>
    public bool IsTruncated { get; set; }
    /// <summary>
    /// 内容类型
    /// </summary>
    public string ContentType { get; set; } = string.Empty;
    /// <summary>
    /// HTTP状态码
    /// </summary>
    public int StatusCode { get; set; }
    /// <summary>
    /// 下载时间（毫秒）
    /// </summary>
    public long DownloadTimeMs { get; set; }
    /// <summary>
    /// 响应头
    /// </summary>
    public Dictionary<string, string> Headers { get; set; } = [];
    /// <summary>
    /// 错误消息
    /// </summary>
    public string ErrorMessage { get; set; } = string.Empty;
    /// <summary>
    /// 是否成功
    /// </summary>
    public bool IsSuccess { get; set; }

    /// <summary>
    /// 错误类型
    /// </summary>
    public string ErrorType { get; set; } = string.Empty;

    /// <summary>
    /// 请求ID
    /// </summary>
    public string RequestId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets 渲染期间捕获的后台 API 响应（仅无头渲染路径会产生，受条数与长度上限约束）。
    /// </summary>
    public List<CapturedApiResponse> ApiResponses { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether 服务端返回 304：内容没变，本次没有正文.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 304 不是失败，也不是"抓到一页新内容"：它只说明"上次那份还是最新的"。
    /// 单独一个标记而不是靠 <see cref="StatusCode"/> 判断，是因为调用方要据此**跳过解析与存储**，
    /// 又不能让"Content 为空"被当成下载失败（引擎里确实有这种判断）。
    /// </para>
    /// <para>
    /// <see cref="IsSuccess"/> 同时为 <c>true</c>：从"这次确认过了"的角度它是成功的。
    /// </para>
    /// </remarks>
    public bool NotModified { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 本条是「用户按了停止」导致的中断，而不是失败.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 退避等待现在可被停止请求打断（第 129 项），中断后返回的就是这个标记而不是一次失败。
    /// 引擎据此**不记死信、不计错误、不记失败率**：用户主动停止不是站点的问题，
    /// 若算进错误，一按停止就会凭空多出十几条 Network 错误，错误统计页立刻失真。
    /// </para>
    /// <para>
    /// 刻意加 <see cref="JsonIgnoreAttribute"/>：这是内部信号，不该进导出、重放与 /statistics 的响应体，
    /// 否则每个调用方都要重新理解一个"既不是成功也不是失败"的新字段。
    /// </para>
    /// </remarks>
    [JsonIgnore]
    public bool IsCanceled { get; set; }

    /// <summary>
    /// Gets or sets 内容质量：ShellOnly 表示命中了 JS 渲染判定却没拿到渲染结果，
    /// 落库内容只是空壳，统计上必须单独计一笔，不能当成功内容掩盖掉。
    /// </summary>
    public ContentQuality ContentQuality { get; set; } = ContentQuality.Normal;

    /// <summary>
    /// Gets or sets 服务端在 <c>Retry-After</c> 里要求的等待秒数，没写这个头则为 null。
    /// </summary>
    /// <remarks>
    /// 只有失败路径（429 等）才会填：站点明确说了"过多久再来"，这个数字必须传到调度器，
    /// 否则域名冷却只能按自己的配置算——站点要 4 秒、我们按 1 秒回来，等于又撞一次墙。
    /// HTTP-date 形式已由 <see cref="RetryAfterHeader"/> 折成秒数。
    /// </remarks>
    public double? RetryAfterSeconds { get; set; }
}
