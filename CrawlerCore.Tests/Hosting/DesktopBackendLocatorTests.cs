// <copyright file="DesktopBackendLocatorTests.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace CrawlerCore.Tests.Hosting;

using CrawlerFramework.CrawlerCore.Hosting;
using Xunit;

/// <summary>
/// 桌面壳"找后端"的规则：目录怎么定、exe 去哪找、端口按什么顺序试.
/// </summary>
/// <remarks>
/// <para>这批用例存在的理由是覆盖缺口：壳是 <c>net9.0-windows</c> 的界面程序集，测试项目引用不了它，
/// 于是"找后端"这段一直只靠真机双击验证。规则下沉到 <see cref="DesktopBackendLocator"/> 后，
/// 安装形态（<c>{app}\desktop</c> + <c>{app}</c>）和开发形态（仓库根下的 CrawlerMonitor 输出）都能在这里钉住。</para>
/// </remarks>
public sealed class DesktopBackendLocatorTests
{
    private const string BackendExe = "CrawlerMonitor.exe";

    /// <summary>环境变量指到一个存在的目录时，就用它（开发时壳和后端分居两棵树）。</summary>
    [Fact]
    public void ResolveAppDirectory_UsesEnvironmentOverride()
    {
        var root = NewTempDirectory();
        try
        {
            var backend = Path.Combine(root, "backend");
            Directory.CreateDirectory(backend);
            File.WriteAllText(Path.Combine(backend, BackendExe), string.Empty);

            var resolution = DesktopBackendLocator.ResolveAppDirectory(
                Path.Combine(root, "desktop"),
                backend);

            Assert.Equal("环境变量", resolution.Source);
            Assert.Equal(backend, resolution.Directory.TrimEnd(Path.DirectorySeparatorChar));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>环境变量指到不存在的目录时忽略它，继续按常规规则找（不能因此把启动拦住）。</summary>
    [Fact]
    public void ResolveAppDirectory_IgnoresMissingEnvironmentOverride()
    {
        var root = NewTempDirectory();
        try
        {
            var baseDirectory = Path.Combine(root, "app");
            Directory.CreateDirectory(baseDirectory);
            File.WriteAllText(Path.Combine(baseDirectory, BackendExe), string.Empty);

            var resolution = DesktopBackendLocator.ResolveAppDirectory(
                baseDirectory,
                Path.Combine(root, "does-not-exist"));

            Assert.Equal("同目录", resolution.Source);
            Assert.Equal(baseDirectory, resolution.Directory.TrimEnd(Path.DirectorySeparatorChar));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>安装形态：壳在 <c>{app}\desktop</c>，后端在上一层 <c>{app}</c>。</summary>
    [Fact]
    public void ResolveAppDirectory_FindsBackendInParentDirectory()
    {
        var root = NewTempDirectory();
        try
        {
            var app = Path.Combine(root, "app");
            var desktop = Path.Combine(app, "desktop");
            Directory.CreateDirectory(desktop);
            File.WriteAllText(Path.Combine(app, BackendExe), string.Empty);

            var resolution = DesktopBackendLocator.ResolveAppDirectory(desktop, null);

            Assert.Equal("上一层", resolution.Source);
            Assert.Equal(app, resolution.Directory.TrimEnd(Path.DirectorySeparatorChar));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// 开发形态：壳在 <c>CrawlerDesktop\bin\Debug\net9.0-windows</c>，
    /// 后端在 <c>CrawlerMonitor\bin\Debug\net9.0\win-x64</c>——不同子树，只能顺着解决方案文件回仓库根再往下找。
    /// </summary>
    [Fact]
    public void ResolveAppDirectory_FindsBackendViaSolutionRoot()
    {
        var root = NewTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "CrawlerFramework.sln"), string.Empty);
            var backend = Path.Combine(root, "CrawlerMonitor", "bin", "Debug", "net9.0", "win-x64");
            Directory.CreateDirectory(backend);
            File.WriteAllText(Path.Combine(backend, BackendExe), string.Empty);

            var shell = Path.Combine(root, "CrawlerDesktop", "bin", "Debug", "net9.0-windows");
            Directory.CreateDirectory(shell);

            var resolution = DesktopBackendLocator.ResolveAppDirectory(shell, null);

            Assert.Equal("解决方案目录", resolution.Source);
            Assert.Equal(backend, resolution.Directory.TrimEnd(Path.DirectorySeparatorChar));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// 仓库里有两份后端 exe 时优先 <c>win-x64</c> 那份：<c>bin\Debug\net9.0\</c> 下的历史产物构建不再更新，
    /// 挑它是"能启动但页面 500"。这条用例故意让那份旧文件的写入时间更新，确保优先级来自路径而不是时间。
    /// </summary>
    [Fact]
    public void ResolveAppDirectory_PrefersWinX64OutputOverStaleCopy()
    {
        var root = NewTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "CrawlerFramework.sln"), string.Empty);

            var stale = Path.Combine(root, "CrawlerMonitor", "bin", "Debug", "net9.0");
            Directory.CreateDirectory(stale);
            var staleExe = Path.Combine(stale, BackendExe);
            File.WriteAllText(staleExe, string.Empty);

            var published = Path.Combine(stale, "win-x64");
            Directory.CreateDirectory(published);
            var publishedExe = Path.Combine(published, BackendExe);
            File.WriteAllText(publishedExe, string.Empty);

            File.SetLastWriteTimeUtc(staleExe, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(publishedExe, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            var shell = Path.Combine(root, "CrawlerDesktop", "bin", "Debug", "net9.0-windows");
            Directory.CreateDirectory(shell);

            var resolution = DesktopBackendLocator.ResolveAppDirectory(shell, null);

            Assert.Equal("解决方案目录", resolution.Source);
            Assert.Equal(published, resolution.Directory.TrimEnd(Path.DirectorySeparatorChar));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>哪儿都找不到就退回起点，让报错文案能说清"我在哪儿找的"。</summary>
    [Fact]
    public void ResolveAppDirectory_FallsBackToStartDirectory()
    {
        var root = NewTempDirectory();
        try
        {
            var shell = Path.Combine(root, "orphan");
            Directory.CreateDirectory(shell);

            var resolution = DesktopBackendLocator.ResolveAppDirectory(shell, null);

            Assert.Equal("起点", resolution.Source);
            Assert.Equal(shell, resolution.Directory.TrimEnd(Path.DirectorySeparatorChar));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>exe 在同目录或上一层都能找到；都没有返回 <c>null</c>。</summary>
    [Fact]
    public void LocateBackendExe_ChecksSelfThenParentOnly()
    {
        var root = NewTempDirectory();
        try
        {
            var app = Path.Combine(root, "app");
            var desktop = Path.Combine(app, "desktop");
            Directory.CreateDirectory(desktop);

            Assert.Null(DesktopBackendLocator.LocateBackendExe(desktop));

            var exe = Path.Combine(app, BackendExe);
            File.WriteAllText(exe, string.Empty);

            Assert.Equal(exe, DesktopBackendLocator.LocateBackendExe(desktop));
            Assert.Equal(exe, DesktopBackendLocator.LocateBackendExe(app));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>候选端口默认是「壳偏好 5180 → 后端默认 5000」，配置里没写端口时不多不少两条。</summary>
    [Fact]
    public void CandidatePorts_DefaultsToPreferredThenBackendDefault()
    {
        var root = NewTempDirectory();
        try
        {
            Assert.Equal(
                new[] { DesktopBackendLocator.PreferredPort, DesktopBackendLocator.BackendDefaultPort },
                DesktopBackendLocator.CandidatePorts(root));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>
    /// 配置里显式写了别的端口（如 8899）时要成为候选——第 116 项之前壳只认 5180，
    /// 后端按自己的配置在 8899 上跑得好好的，壳却报"连不上"。
    /// </summary>
    [Fact]
    public void CandidatePorts_AppendsConfiguredPort()
    {
        var root = NewTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(root, "appsettings.json"),
                """{ "Urls": "http://127.0.0.1:8899" }""");

            var ports = DesktopBackendLocator.CandidatePorts(root);

            Assert.Equal(3, ports.Count);
            Assert.Equal(8899, ports[2]);
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>Kestrel 端点写法也要认（<c>Kestrel:Endpoints:*:Url</c>），且去重。</summary>
    [Fact]
    public void ResolveConfiguredPorts_ReadsKestrelEndpointsAndDeduplicates()
    {
        var root = NewTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(root, "appsettings.json"),
                """
                {
                  "urls": "http://127.0.0.1:5180;http://127.0.0.1:8899",
                  "Kestrel": {
                    "Endpoints": {
                      "Http": { "Url": "http://127.0.0.1:8899" },
                      "Https": { "Url": "https://127.0.0.1:9443" }
                    }
                  }
                }
                """);

            Assert.Equal(new[] { 5180, 8899, 9443 }, DesktopBackendLocator.ResolveConfiguredPorts(root));
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>配置文件坏了只是"少一个候选"，不能抛——真正的错误由后端自己报。</summary>
    [Fact]
    public void ResolveConfiguredPorts_ToleratesBrokenJson()
    {
        var root = NewTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "appsettings.json"), "{ \"Urls\": ");

            Assert.Empty(DesktopBackendLocator.ResolveConfiguredPorts(root));
            Assert.Equal(2, DesktopBackendLocator.CandidatePorts(root).Count);
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>从 URL 抠端口：越界（0、70000）、非数字、重复都要挡掉。</summary>
    [Fact]
    public void AddPortFromUrl_IgnoresOutOfRangeAndDuplicates()
    {
        var ports = new List<int>();

        DesktopBackendLocator.AddPortFromUrl(null, ports);
        DesktopBackendLocator.AddPortFromUrl("   ", ports);
        DesktopBackendLocator.AddPortFromUrl("http://127.0.0.1:70000", ports);
        DesktopBackendLocator.AddPortFromUrl("http://127.0.0.1:0", ports);
        DesktopBackendLocator.AddPortFromUrl("http://127.0.0.1", ports);
        DesktopBackendLocator.AddPortFromUrl("http://127.0.0.1:8899", ports);
        DesktopBackendLocator.AddPortFromUrl("http://127.0.0.1:8899", ports);

        Assert.Equal(new[] { 8899 }, ports);
    }

    private static string NewTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"crawler-locator-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Delete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清不掉不影响结论
        }
    }
}
