// <copyright file="SessionConfig.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    using System.Collections.Generic;

    /// <summary>
    /// 会话配置节：Cookie 的初始注入与跨运行持久化.
    /// </summary>
    /// <remarks>
    /// <para>默认全部关闭：Cookie 往往就是凭据本身，**不该在没人要求的情况下落盘**。</para>
    /// <para>两件事分开配置：<see cref="SeedCookies"/> 是"手工贴一个登录态进来"（不需要持久化也生效），
    /// <see cref="PersistCookies"/> 是"把服务端 Set-Cookie 续期后的结果存下来，下次接着用"。</para>
    /// </remarks>
    public class SessionConfig
    {
        /// <summary>
        /// Gets or sets a value indicating whether 是否把 Cookie 存到 <see cref="CookieFile"/>（默认 false）.
        /// </summary>
        public bool PersistCookies { get; set; }

        /// <summary>
        /// Gets or sets Cookie 文件路径（相对内容根目录）；留空时用 <c>metadata/cookies.json</c>.
        /// </summary>
        public string? CookieFile { get; set; }

        /// <summary>
        /// Gets or sets 初始 Cookie：键为主机名（如 <c>example.com</c>），值为 <c>a=1; b=2</c> 形式的 Cookie 头.
        /// </summary>
        /// <remarks>
        /// 只支持"按主机"这一个粒度：这是"从浏览器里复制一段 Cookie 头贴进来"的最短路径，
        /// 不需要用户理解 domain/path/expires。细粒度控制交给 <see cref="CookieFile"/> 里的完整记录。
        /// </remarks>
        public Dictionary<string, string> SeedCookies { get; set; } = new ();
    }
}
