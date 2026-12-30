// <copyright file="IConfigService.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace  CrawlerFramework.CrawlerInterFaces.Interfaces.Configuration
{
    using System;
    using System.IO;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Consul;
    using CrawlerFramework.CrawlerEntity.Configuration;
    using Microsoft.Extensions.Logging;

    /// <summary>
    /// 配置服务接口，定义了加载、保存和获取配置的方法.
    /// </summary>
    public interface IConfigService
    {
        /// <summary>
        /// 配置改变事件，当配置发生变化时触发.
        /// </summary>
        event EventHandler<ConfigChangedEventArgs> ConfigChanged;

        /// <summary>
        /// 异步加载配置.
        /// </summary>
        /// <param name="configPath">配置文件路径（可选，仅适用于文件配置服务）.</param>
        /// <returns>应用爬虫配置实例.</returns>
        Task<AppCrawlerConfig> LoadConfigAsync(string? configPath = null);

        /// <summary>
        /// 异步保存配置.
        /// </summary>
        /// <param name="config">要保存的应用爬虫配置实例.</param>
        /// <param name="configPath">配置文件路径（可选，仅适用于文件配置服务）.</param>
        /// <returns>任务.</returns>
        Task SaveConfigAsync(AppCrawlerConfig config, string? configPath = null);

        /// <summary>
        /// 获取当前配置实例.
        /// </summary>
        /// <returns>当前应用爬虫配置实例.</returns>
        AppCrawlerConfig GetCurrentConfig();

        /// <summary>
        /// 与"配置的权威来源"对齐一次：文件配置服务会在文件被改动时重新加载，其它实现直接返回当前版本号.
        /// </summary>
        /// <returns>对齐之后的配置版本号（用于判断别人有没有在你之后改过）.</returns>
        /// <remarks>
        /// 默认实现返回 <see cref="ConfigFileRevision.Missing"/> 且不做事：Consul 之类的实现没有本地文件，
        /// 拿不到"别人改过"这个信号，宁可明说拿不到（版本号 missing），也不要编一个假版本号让冲突检测失效。
        /// </remarks>
        Task<string> SyncWithDiskAsync() => Task.FromResult(ConfigFileRevision.Missing);

        /// <summary>
        /// 从权威来源重新加载一次，失败时保留当前配置.
        /// </summary>
        /// <returns>加载结果.</returns>
        /// <remarks>
        /// 默认实现什么都不读、直接报"不支持"，并声明保留了当前配置：
        /// 调用方拿到 <see cref="ConfigReloadResult.Success"/> 为 false 时不该继续往下写，
        /// 而报成功却什么都没做是更坏的结果。
        /// </remarks>
        Task<ConfigReloadResult> TryReloadAsync() => Task.FromResult(new ConfigReloadResult
        {
            Success = false,
            KeptPreviousConfig = true,
            Errors = ["当前配置实现不支持从来源重新加载"],
        });

        /// <summary>
        /// 上一次重载失败的原因；没有失败时为 null.
        /// </summary>
        /// <remarks>
        /// 给"页面该不该提示配置有问题"用：文件被手改坏之后，内存里保留的是上一份好配置，
        /// 但界面上看不出任何异常，用户会以为"我改的还是生效的"。
        /// </remarks>
        string? LastReloadError => null;

        /// <summary>
        /// 上一次保存时，因原文件不是合法 JSON 而留下的备份路径；没有备份则为 null.
        /// </summary>
        /// <remarks>
        /// 文件被手改坏时不允许保存会让用户走进死路（既读不出来也写不回去），
        /// 所以保存会把原文备份一份再整份写入；这个值让接口能告诉用户备份去了哪里。
        /// </remarks>
        string? LastBrokenBackupPath => null;

        /// <summary>
        /// 把配置恢复成出厂默认.
        /// </summary>
        /// <returns>恢复结果（<see cref="ConfigReloadResult.BackupPath"/> 是恢复之前的原文备份）.</returns>
        /// <remarks>
        /// 默认实现只报不支持、不写任何东西。"恢复默认"要一次抹掉用户全部手工配置，
        /// 一个实现如果没法先备份再写，就不该假装做了。
        /// </remarks>
        Task<ConfigReloadResult> ResetToDefaultAsync() => Task.FromResult(new ConfigReloadResult
        {
            Success = false,
            KeptPreviousConfig = true,
            Errors = ["当前配置实现不支持恢复默认"],
        });

        /// <summary>
        /// 撤回上一次"恢复默认"：把当时留下的备份原样写回去并重新加载.
        /// </summary>
        /// <returns>撤回结果.</returns>
        /// <remarks>
        /// 恢复默认没有撤回按钮的话，用户点错一次就得自己翻文件历史——而多数人手上没有历史。
        /// 只认服务端自己记下的备份路径（不接受调用方传路径），避免被指到任意文件上去。
        /// </remarks>
        Task<ConfigReloadResult> RestoreFromResetBackupAsync() => Task.FromResult(new ConfigReloadResult
        {
            Success = false,
            KeptPreviousConfig = true,
            Errors = ["当前配置实现不支持撤回恢复默认"],
        });

        /// <summary>
        /// 上一次"恢复默认"留下的备份路径；撤回成功后清空，没有则为 null.
        /// </summary>
        string? LastResetBackupPath => null;
    }
}
