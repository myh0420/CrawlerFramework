// <copyright file="PlaywrightBrowserLocatorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerFramework.CrawlerCore.Tests.Downloader;

using CrawlerFramework.CrawlerDownloader.Headless;
using Xunit;

/// <summary>
/// PlaywrightBrowserLocator 的单元测试。
/// </summary>
public class PlaywrightBrowserLocatorTests
{
    /// <summary>
    /// 空目录视为未安装。
    /// </summary>
    [Fact]
    public void FindInstalledBrowser_EmptyDirectory_ReturnsNull()
    {
        var root = CreateTempRoot();

        try
        {
            Assert.Null(PlaywrightBrowserLocator.FindInstalledBrowser(root));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// 版本目录下存在 chrome.exe 即视为已安装。
    /// </summary>
    [Fact]
    public void FindInstalledBrowser_WithChromeExecutable_ReturnsVersionDirectory()
    {
        var root = CreateTempRoot();

        try
        {
            var versionDirectory = Path.Combine(root, "chromium-1148");
            var executable = Path.Combine(versionDirectory, "chrome-win", "chrome.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllText(executable, string.Empty);

            Assert.Equal(versionDirectory, PlaywrightBrowserLocator.FindInstalledBrowser(root));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// headless shell 也算装好（无头模式实际用的就是它）。
    /// </summary>
    [Fact]
    public void FindInstalledBrowser_WithHeadlessShell_ReturnsVersionDirectory()
    {
        var root = CreateTempRoot();

        try
        {
            var versionDirectory = Path.Combine(root, "chromium_headless_shell-1148");
            var executable = Path.Combine(versionDirectory, "chrome-win", "headless_shell.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllText(executable, string.Empty);

            Assert.Equal(versionDirectory, PlaywrightBrowserLocator.FindInstalledBrowser(root));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// 只有目录没有可执行文件时仍判为未安装。
    /// </summary>
    [Fact]
    public void FindInstalledBrowser_DirectoryWithoutExecutable_ReturnsNull()
    {
        var root = CreateTempRoot();

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "chromium-1148", "chrome-win"));

            Assert.Null(PlaywrightBrowserLocator.FindInstalledBrowser(root));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// 创建临时根目录。
    /// </summary>
    /// <returns>临时目录路径。</returns>
    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-browser-locator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>
    /// 删除临时目录。
    /// </summary>
    /// <param name="root">根目录。</param>
    private static void Delete(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果
        }
    }
}