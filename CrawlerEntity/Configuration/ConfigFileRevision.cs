// <copyright file="ConfigFileRevision.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerEntity.Configuration
{
    using System;
    using System.IO;
    using System.Security.Cryptography;

    /// <summary>
    /// 配置文件版本号：按文件内容算一个短指纹，用来判断"这份配置还是不是我打开页面时看到的那一份"。
    /// </summary>
    /// <remarks>
    /// <para>为什么不用修改时间：两个入口（桌面壳 + 网页）跑在不同进程里，写文件是先写 <c>.tmp</c> 再改名，
    /// 改名后的 mtime 精度与"同一秒内的两次保存"足够重叠；而长度也可能一样（只改了一个数字）。
    /// 内容指纹没有这些模糊地带。</para>
    /// <para>为什么不加文件锁：锁会把"两个入口同时开着"变成"第二个入口报错"，而用户要的是
    /// 两个入口都能用、只是不要静默覆盖。版本号能做的是"发现冲突并拒绝"，这比拦住所有写更合适。</para>
    /// </remarks>
    public static class ConfigFileRevision
    {
        /// <summary>
        /// 文件不存在（或读不到）时的版本号。合法版本号都是 16 位十六进制，不会与它撞。
        /// </summary>
        public const string Missing = "missing";

        /// <summary>
        /// 计算指定配置文件的版本号.
        /// </summary>
        /// <param name="path">配置文件路径.</param>
        /// <returns>16 位十六进制字符串；文件不存在或读不到时返回 <see cref="Missing"/>.</returns>
        public static string Compute(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Missing;
            }

            try
            {
                if (!File.Exists(path))
                {
                    return Missing;
                }

                // FileShare.ReadWrite：另一个进程正在写 .tmp 或刚改名时，读不应被拒绝。
                // 读到的内容要么是旧的完整文件、要么是新的完整文件（改名是原子的），不会是半份。
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var hash = SHA256.HashData(stream);
                return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Missing;
            }
        }
    }
}
