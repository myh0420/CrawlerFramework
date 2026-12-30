// <copyright file="DesktopBackendLocator.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrawlerFramework.CrawlerCore.Hosting;

/// <summary>
/// 桌面壳找后端的那套规则：程序目录怎么定、后端 exe 去哪找、监听端口按什么顺序试。
///
/// <para>
/// 放在 CrawlerCore 而不是 WinForms 壳里，是为了让这套规则能被 CI 覆盖：
/// 壳是 net9.0-windows 的界面程序集，测试项目引用不了它，于是"只靠真机实测"。
/// </para>
/// </summary>
public static class DesktopBackendLocator
{
    /// <summary>指定后端目录的环境变量（开发时壳和后端分居两棵树里用）。</summary>
    public const string AppDirectoryEnvironmentVariable = "CRAWLER_DESKTOP_APPDIR";

    /// <summary>后端可执行文件名。</summary>
    public const string BackendExeName = "CrawlerMonitor.exe";

    /// <summary>解决方案文件名：向上探测开发形态目录时靠它认出仓库根。</summary>
    public const string SolutionFileName = "CrawlerFramework.sln";

    /// <summary>壳自己拉起后端时固定用的端口。</summary>
    public const int PreferredPort = 5180;

    /// <summary>后端没配 <c>urls</c> 时 ASP.NET 用的默认端口。</summary>
    public const int BackendDefaultPort = 5000;

    private static readonly string[] ConfigFileNames = ["appsettings.json", "appsettings.Production.json"];

    /// <summary>
    /// 定下"后端在哪"。按顺序：环境变量 → 起点目录（含父目录有 exe）→ 解决方案目录下的 CrawlerMonitor 输出。
    /// </summary>
    /// <param name="baseDirectory">起点：壳自己的 <c>AppContext.BaseDirectory</c>。</param>
    /// <param name="overrideDirectory">环境变量里的值，没设传 null。</param>
    /// <returns>目录，以及这个目录是按哪条规则定下来的（便于日志讲清楚）。</returns>
    public static DirectoryResolution ResolveAppDirectory(string baseDirectory, string? overrideDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        if (!string.IsNullOrWhiteSpace(overrideDirectory) && Directory.Exists(overrideDirectory))
        {
            return new DirectoryResolution(overrideDirectory, "环境变量");
        }

        var trimmed = baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (File.Exists(Path.Combine(trimmed, BackendExeName)))
        {
            return new DirectoryResolution(trimmed, "同目录");
        }

        var parent = Directory.GetParent(trimmed)?.FullName;
        if (parent is not null && File.Exists(Path.Combine(parent, BackendExeName)))
        {
            return new DirectoryResolution(parent, "上一层");
        }

        // 开发形态：壳在 CrawlerDesktop\bin\Debug\net9.0-windows，后端在 CrawlerMonitor\bin\Debug\net9.0\win-x64，
        // 两者不在同一棵子树里，只能顺着解决方案文件回到仓库根再往下找。
        var fromSolution = LocateFromSolutionRoot(trimmed);
        if (fromSolution is not null)
        {
            return new DirectoryResolution(fromSolution, "解决方案目录");
        }

        return new DirectoryResolution(trimmed, "起点");
    }

    /// <summary>在目录本身和它的上一层找后端 exe。</summary>
    /// <param name="appDirectory">后端目录。</param>
    /// <returns>exe 全路径；找不到返回 <c>null</c>。</returns>
    public static string? LocateBackendExe(string appDirectory)
    {
        var same = Path.Combine(appDirectory, BackendExeName);
        if (File.Exists(same))
        {
            return same;
        }

        var parent = Directory.GetParent(appDirectory)?.FullName;
        if (parent is not null)
        {
            var inParent = Path.Combine(parent, BackendExeName);
            if (File.Exists(inParent))
            {
                return inParent;
            }
        }

        return null;
    }

    /// <summary>
    /// 候选端口，按优先级：壳偏好的 5180 → 后端默认的 5000 → 后端 appsettings 里写的。
    /// </summary>
    /// <param name="appDirectory">后端目录（配置从这里读）。</param>
    /// <returns>去重保序的候选端口。</returns>
    public static IReadOnlyList<int> CandidatePorts(string appDirectory)
    {
        var ports = new List<int> { PreferredPort, BackendDefaultPort };
        foreach (var port in ResolveConfiguredPorts(appDirectory))
        {
            if (!ports.Contains(port))
            {
                ports.Add(port);
            }
        }

        return ports;
    }

    /// <summary>
    /// 从后端的 appsettings 里读监听端口（<c>urls</c>/<c>Urls</c> 与 <c>Kestrel:Endpoints:*:Url</c>）。
    /// 读不懂就返回空——这里只是"多一个候选"，不该因为它把启动拦住。
    /// </summary>
    /// <param name="appDirectory">后端目录。</param>
    /// <returns>配置里出现的端口，按出现顺序。</returns>
    public static IReadOnlyList<int> ResolveConfiguredPorts(string appDirectory)
    {
        var ports = new List<int>();
        foreach (var fileName in ConfigFileNames)
        {
            var path = Path.Combine(appDirectory, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(
                    File.ReadAllText(path),
                    new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });

                CollectPorts(document.RootElement, ports);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // 配置文件坏了由后端自己报（它有一整套错误提示），壳这边忽略即可
            }
        }

        return ports;
    }

    /// <summary>从一段 URL 里抠端口（<c>http://127.0.0.1:8899</c> → 8899）。</summary>
    /// <param name="url">URL 或含端口的一串文本。</param>
    /// <param name="ports">收集用的列表，重复的不加。</param>
    public static void AddPortFromUrl(string? url, List<int> ports)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        foreach (Match match in Regex.Matches(url, ":([0-9]{2,5})"))
        {
            if (int.TryParse(match.Groups[1].Value, out var port)
                && port > 0
                && port < 65536
                && !ports.Contains(port))
            {
                ports.Add(port);
            }
        }
    }

    private static void CollectPorts(JsonElement root, List<int> ports)
    {
        foreach (var key in new[] { "urls", "Urls" })
        {
            if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
            {
                AddPortFromUrl(value.GetString(), ports);
            }
        }

        if (!root.TryGetProperty("Kestrel", out var kestrel)
            || !kestrel.TryGetProperty("Endpoints", out var endpoints)
            || endpoints.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var endpoint in endpoints.EnumerateObject())
        {
            if (endpoint.Value.ValueKind == JsonValueKind.Object
                && endpoint.Value.TryGetProperty("Url", out var url)
                && url.ValueKind == JsonValueKind.String)
            {
                AddPortFromUrl(url.GetString(), ports);
            }
        }
    }

    private static string? LocateFromSolutionRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, SolutionFileName)))
            {
                return LocateNewestBackendUnder(Path.Combine(current.FullName, "CrawlerMonitor"));
            }

            current = current.Parent;
        }

        return null;
    }

    private static string? LocateNewestBackendUnder(string monitorRoot)
    {
        if (!Directory.Exists(monitorRoot))
        {
            return null;
        }

        try
        {
            var files = Directory
                .GetFiles(monitorRoot, BackendExeName, SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .ToList();

            // bin\Debug\net9.0\ 下那份 exe 是历史遗留（构建不再更新它），优先挑 win-x64 输出
            var published = files
                .Where(f => f.DirectoryName?.Contains("win-x64", StringComparison.OrdinalIgnoreCase) == true)
                .ToList();
            var pool = published.Count > 0 ? published : files;

            return pool
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.DirectoryName)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>后端目录，以及它是按哪条规则定下来的。</summary>
/// <param name="Directory">目录全路径。</param>
/// <param name="Source">规则名：环境变量 / 同目录 / 上一层 / 解决方案目录 / 起点。</param>
public readonly record struct DirectoryResolution(string Directory, string Source);
