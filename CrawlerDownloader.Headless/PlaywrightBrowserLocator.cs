// <copyright file="PlaywrightBrowserLocator.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerDownloader.Headless;

using System.IO;

/// <summary>
/// 按目录约定判断 Playwright 的 Chromium 是否已安装。
/// </summary>
/// <remarks>
/// 只做文件系统检查，<b>不启动浏览器</b>：启动体检不能为了探活把 Chromium 拉起来（秒级开销），
/// 也不能因为浏览器缺失就让服务起不来。
/// </remarks>
public static class PlaywrightBrowserLocator
{
    /// <summary>
    /// 查找已安装的 Chromium 目录。
    /// </summary>
    /// <param name="browsersPath">显式指定的浏览器根目录；为空时读 <c>PLAYWRIGHT_BROWSERS_PATH</c>，再退回平台默认目录。</param>
    /// <returns>命中的浏览器目录；未安装时返回 <c>null</c>。</returns>
    public static string? FindInstalledBrowser(string? browsersPath = null)
    {
        foreach (var root in GetSearchRoots(browsersPath))
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.EnumerateDirectories(root, "chromium*");
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                if (ContainsExecutable(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 列出候选根目录：显式路径 → 环境变量 → 各平台默认安装位置。
    /// </summary>
    /// <param name="browsersPath">显式指定的根目录。</param>
    /// <returns>候选根目录。</returns>
    private static IEnumerable<string> GetSearchRoots(string? browsersPath)
    {
        if (!string.IsNullOrWhiteSpace(browsersPath))
        {
            yield return browsersPath;
            yield break;
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && fromEnvironment != "0")
        {
            yield return fromEnvironment;
            yield break;
        }

        // PLAYWRIGHT_BROWSERS_PATH=0 时浏览器装在包目录里，这种情况按“未安装”处理，
        // 让体检给出明确提示，而不是让用户面对一个每次命中壳页才报错的运行时。
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ms-playwright");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library",
                "Caches",
                "ms-playwright");
        }
        else
        {
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".cache",
                "ms-playwright");
        }
    }

    /// <summary>
    /// 目录里是否存在 Chromium 可执行文件（完整版或 headless shell）。
    /// </summary>
    /// <param name="directory">浏览器版本目录。</param>
    /// <returns>是否存在。</returns>
    private static bool ContainsExecutable(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "chrome.exe", SearchOption.AllDirectories).Any()
                || Directory.EnumerateFiles(directory, "headless_shell.exe", SearchOption.AllDirectories).Any()
                || Directory.EnumerateFiles(directory, "chrome", SearchOption.AllDirectories).Any()
                || Directory.EnumerateFiles(directory, "headless_shell", SearchOption.AllDirectories).Any();
        }
        catch (Exception)
        {
            return false;
        }
    }
}