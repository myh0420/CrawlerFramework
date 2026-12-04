// <copyright file="AesSecurityService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerCore.Security
{
    using System;
    using System.IO;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading.Tasks;
    using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

    /// <summary>
    /// AES加密服务实现，使用AES-256算法提供加密解密功能。
    /// </summary>
    public class AesSecurityService : ISecurityService
    {
        /// <summary>
        /// 日志记录器实例。
        /// </summary>
        private readonly ILogger<AesSecurityService> logger;

        /// <summary>
        /// 密钥派生用的固定盐值（应用级 pepper），保证同一密钥可稳定派生出相同的 Key/IV。
        /// </summary>
        private static readonly byte[] KdfSalt = Encoding.UTF8.GetBytes("CrawlerFramework.Aes.v1");

        /// <summary>
        /// 密钥派生迭代次数。
        /// </summary>
        private const int KdfIterations = 100_000;

        /// <summary>
        /// AES加密算法密钥。
        /// </summary>
        private byte[]? key;

        /// <summary>
        /// AES加密算法初始化向量。
        /// </summary>
        private byte[]? iv;

        /// <summary>
        /// 原始密钥材料；为空表示未配置，首次加解密时抛出明确异常。
        /// </summary>
        private readonly string? keyMaterial;

        /// <summary>
        /// 派生密钥时的同步锁。
        /// </summary>
        private readonly object keyLock = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="AesSecurityService"/> class.
        /// 初始化 <see cref="AesSecurityService"/> 类的新实例。
        /// </summary>
        /// <param name="logger">日志记录器实例（可选）。</param>
        /// <param name="encryptionKey">加密密钥（可选，未传时读取环境变量 CRAWLER_AES_KEY）。</param>
        /// <param name="initializationVector">初始化向量（可选，未传时由密钥派生）。</param>
        public AesSecurityService(
            ILogger<AesSecurityService>? logger,
            string? encryptionKey = null,
            string? initializationVector = null)
        {
            this.logger = logger ?? NullLogger<AesSecurityService>.Instance;

            // 密钥来源优先级：显式参数 > 环境变量。不再内置任何默认密钥。
            this.keyMaterial = !string.IsNullOrWhiteSpace(encryptionKey)
                ? encryptionKey
                : Environment.GetEnvironmentVariable("CRAWLER_AES_KEY");

            if (string.IsNullOrWhiteSpace(this.keyMaterial))
            {
                this.logger.LogWarning(
                    "AES key is not configured. Set the CRAWLER_AES_KEY environment variable before using encryption features.");
                return;
            }

            this.DeriveKey(this.keyMaterial, initializationVector);
        }

        /// <summary>
        /// 由密钥材料派生 32 字节 Key 与 16 字节 IV。
        /// </summary>
        /// <param name="material">密钥材料。</param>
        /// <param name="initializationVector">显式指定的 IV，为空时由密钥派生。</param>
        private void DeriveKey(string material, string? initializationVector)
        {
            using var kdf = new Rfc2898DeriveBytes(material, KdfSalt, KdfIterations, HashAlgorithmName.SHA256);
            this.key = kdf.GetBytes(32);

            if (!string.IsNullOrWhiteSpace(initializationVector))
            {
                this.iv = Encoding.UTF8.GetBytes(initializationVector.PadRight(16)[..16]);
                return;
            }

            // 使用不同的盐派生 IV，保持与历史密文格式兼容（同一密钥稳定可解）
            using var ivKdf = new Rfc2898DeriveBytes(material + ":iv", KdfSalt, KdfIterations, HashAlgorithmName.SHA256);
            this.iv = ivKdf.GetBytes(16);
        }

        /// <summary>
        /// 获取已派生的 Key/IV，未配置密钥时抛出明确异常。
        /// </summary>
        /// <returns>Key 与 IV。</returns>
        /// <exception cref="InvalidOperationException">未配置加密密钥时抛出。</exception>
        private (byte[] Key, byte[] Iv) GetKeyMaterial()
        {
            lock (this.keyLock)
            {
                if (this.key == null || this.iv == null)
                {
                    if (string.IsNullOrWhiteSpace(this.keyMaterial))
                    {
                        throw new InvalidOperationException(
                            "AES 加密密钥未配置：请通过构造函数传入 encryptionKey，或设置环境变量 CRAWLER_AES_KEY 后重试。");
                    }

                    this.DeriveKey(this.keyMaterial, null);
                }

                return (this.key!, this.iv!);
            }
        }

        /// <summary>
        /// 异步加密字符串。
        /// </summary>
        /// <param name="plainText">要加密的明文。</param>
        /// <returns>加密后的字符串。</returns>
        public async Task<string> EncryptAsync(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
            {
                return plainText;
            }

            try
            {
                using var aesAlg = Aes.Create();
                var (keyBytes, ivBytes) = this.GetKeyMaterial();
                aesAlg.Key = keyBytes;
                aesAlg.IV = ivBytes;

                ICryptoTransform encryptor = aesAlg.CreateEncryptor(aesAlg.Key, aesAlg.IV);

                using var msEncrypt = new MemoryStream();
                using var csEncrypt = new CryptoStream(msEncrypt, encryptor, CryptoStreamMode.Write);
                using var swEncrypt = new StreamWriter(csEncrypt);

                await swEncrypt.WriteAsync(plainText);
                await swEncrypt.FlushAsync();
                await csEncrypt.FlushFinalBlockAsync();

                byte[] encrypted = msEncrypt.ToArray();
                return Convert.ToBase64String(encrypted);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to encrypt text");
                throw;
            }
        }

        /// <summary>
        /// 异步解密字符串。
        /// </summary>
        /// <param name="encryptedText">要解密的密文。</param>
        /// <returns>解密后的明文。</returns>
        public async Task<string> DecryptAsync(string encryptedText)
        {
            if (string.IsNullOrEmpty(encryptedText))
            {
                return encryptedText;
            }

            try
            {
                byte[] cipherText = Convert.FromBase64String(encryptedText);

                using var aesAlg = Aes.Create();
                var (keyBytes, ivBytes) = this.GetKeyMaterial();
                aesAlg.Key = keyBytes;
                aesAlg.IV = ivBytes;

                ICryptoTransform decryptor = aesAlg.CreateDecryptor(aesAlg.Key, aesAlg.IV);

                using var msDecrypt = new MemoryStream(cipherText);
                using var csDecrypt = new CryptoStream(msDecrypt, decryptor, CryptoStreamMode.Read);
                using var srDecrypt = new StreamReader(csDecrypt);

                return await srDecrypt.ReadToEndAsync();
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Failed to decrypt text");
                throw;
            }
        }

        /// <summary>
        /// 异步加密字符串数组。
        /// </summary>
        /// <param name="plainTexts">要加密的明文数组。</param>
        /// <returns>加密后的字符串数组。</returns>
        public async Task<string[]> EncryptArrayAsync(string[] plainTexts)
        {
            if (plainTexts == null || plainTexts.Length == 0)
            {
                return [];
            }

            string[] encryptedTexts = new string[plainTexts.Length];
            for (int i = 0; i < plainTexts.Length; i++)
            {
                encryptedTexts[i] = await this.EncryptAsync(plainTexts[i]);
            }

            return encryptedTexts;
        }

        /// <summary>
        /// 异步解密字符串数组。
        /// </summary>
        /// <param name="encryptedTexts">要解密的密文数组。</param>
        /// <returns>解密后的明文数组。</returns>
        public async Task<string[]> DecryptArrayAsync(string[] encryptedTexts)
        {
            if (encryptedTexts == null || encryptedTexts.Length == 0)
            {
                return [];
            }

            string[] plainTexts = new string[encryptedTexts.Length];
            for (int i = 0; i < encryptedTexts.Length; i++)
            {
                plainTexts[i] = await this.DecryptAsync(encryptedTexts[i]);
            }

            return plainTexts;
        }
    }
}