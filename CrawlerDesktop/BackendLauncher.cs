using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;

namespace CrawlerFramework.CrawlerDesktop;

/// <summary>
/// 管后端进程：探测端口、拉起 <c>CrawlerMonitor.exe</c>、等 <c>/health</c> 就绪、退出时收尾。
///
/// <para>
/// 壳自己不含 Web 服务。这样做有三个好处：后端崩了壳还在（能给退出码与日志位置，
/// 而不是留一个白屏）；同一份后端同时服务「桌面窗口」与「浏览器」两个入口；
/// 已经在跑的实例会被直接复用，不会因为连点两下图标就抢端口。
/// </para>
/// </summary>
internal sealed class BackendLauncher : IDisposable
{
    private const string HealthPath = "/health";
    private const string BackendExeName = "CrawlerMonitor.exe";

    // 修前这里写死 BaseUrl/Port = 5180，而拉起后端时**没传 --urls**：
    // 后端按自己的 appsettings 走 ASP.NET 默认端口 5000，壳却在 5180 上等 /health，
    // 于是"后端明明起来了、页面也能开"，壳却在 120 秒后报"后端没有就绪"。
    private const int PreferredPort = 5180;
    private const int BackendDefaultPort = 5000;
    private const int HealthTimeoutSeconds = 120;
    private const int HealthPollMilliseconds = 700;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private readonly string _appDir;
    private int _port = PreferredPort;
    private Process? _process;
    private StreamWriter? _logWriter;
    private BackendJob? _job;
    private bool _disposed;

    /// <summary>初始化一个后端启动器。</summary>
    /// <param name="appDir">后端所在目录（也是后端的工作目录，<c>crawler_data</c> 落在这里）。</param>
    public BackendLauncher(string appDir) => _appDir = appDir;

    /// <summary>监控页地址（端口由 <see cref="EnsureBackendAsync"/> 定下来后固定）。</summary>
    public string AppUrl => $"http://127.0.0.1:{_port}";

    /// <summary>健康检查地址。</summary>
    public string HealthUrl => this.AppUrl + HealthPath;

    /// <summary>后端是否由本壳拉起、且仍在运行。</summary>
    public bool OwnsRunningBackend => _process is { HasExited: false };

    /// <summary>日志目录，报错时告诉用户去哪看。</summary>
    public string LogDirectory => Path.Combine(_appDir, "logs");

    /// <summary>端口上是否有东西在监听（不判断是谁）。</summary>
    /// <param name="port">要探测的端口。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>有东西在听返回 true。</returns>
    public static async Task<bool> IsPortListeningAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();

            // ConnectAsync 返回 ValueTask，没有 WaitAsync 重载，先转 Task 再加超时
            await client.ConnectAsync("127.0.0.1", port, cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromMilliseconds(700), cancellationToken)
                .ConfigureAwait(false);

            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>端口上的服务是不是我们自己的后端（认 <c>/health</c> 的返回，而不是只认端口通不通）。</summary>
    public static async Task<bool> IsBackendHealthyAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync($"http://127.0.0.1:{port}{HealthPath}", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return body.Contains("\"status\":\"healthy\"", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 保证有一个可用的后端：已在跑就复用，没在跑就拉起并等就绪。
    /// </summary>
    /// <param name="progress">进度文案回调（显示在窗口的覆盖层上）。</param>
    /// <param name="cancellationToken">取消令牌（窗口被关掉时用）。</param>
    /// <returns>一句适合放在状态栏里的结论。</returns>
    public async Task<string> EnsureBackendAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        // 先看有没有已经在跑的本产品后端：壳偏好的 5180、后端默认的 5000、配置文件里写的端口，
        // 谁健康就复用谁。修前只认 5180，于是"后端自己在 5000 上跑得好好的"会被判成"没后端"，
        // 壳再拉一个实例、继续在 5180 上死等 120 秒——用户看到的就是"明明能开页面，壳却说连不上"。
        var candidates = this.CandidatePorts();
        foreach (var candidate in candidates)
        {
            if (await IsBackendHealthyAsync(candidate, cancellationToken).ConfigureAwait(false))
            {
                _port = candidate;
                return $"已连接到运行中的后端（端口 {candidate}）";
            }
        }

        var exePath = LocateBackendExe();
        if (exePath is null)
        {
            throw new FileNotFoundException(
                $"找不到 {BackendExeName}。桌面窗口需要和主程序装在同一个目录树里（壳在 desktop 子目录、后端在上一层）。" + Environment.NewLine +
                $"当前查找起点：{_appDir}");
        }

        // 端口被别的程序占着时不要硬启：硬启只会得到 "address already in use"，用户看不懂
        _port = PreferredPort;
        if (await IsPortListeningAsync(_port, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"端口 {_port} 已被占用，但响应的不是 CrawlerFramework 后端。" + Environment.NewLine +
                "请先关掉占用该端口的程序，再重开桌面窗口。");
        }

        progress.Report($"正在启动本地服务（端口 {_port}）…");
        StartBackend(exePath);

        var deadline = DateTime.UtcNow.AddSeconds(HealthTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await IsBackendHealthyAsync(_port, cancellationToken).ConfigureAwait(false))
            {
                return $"本地服务已就绪（端口 {_port}）";
            }

            if (_process is { HasExited: true })
            {
                throw new InvalidOperationException(
                    $"后端启动后退出，退出码 {_process.ExitCode}。日志见 {LogDirectory}。");
            }

            await Task.Delay(HealthPollMilliseconds, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"{HealthTimeoutSeconds} 秒内端口 {_port} 上的后端没有就绪。日志见 {LogDirectory}。");
    }

    /// <summary>
    /// 可能的端口，按优先级：壳偏好的 5180 → 后端默认的 5000 → 后端 appsettings 里写的。
    /// 去重保序，最多取前几个，避免拿一堆端口去做 700ms×N 的探测。
    /// </summary>
    /// <returns>候选端口。</returns>
    private List<int> CandidatePorts()
    {
        var ports = new List<int> { PreferredPort, BackendDefaultPort };
        foreach (var configured in this.ReadConfiguredPorts())
        {
            if (!ports.Contains(configured))
            {
                ports.Add(configured);
            }
        }

        return ports;
    }

    /// <summary>
    /// 从后端的 appsettings 里读监听端口（<c>urls</c>/<c>Urls</c> 与 <c>Kestrel:Endpoints:*:Url</c>）。
    /// 读不懂就返回空——这里只是"多一个候选"，不该因为它抛异常把启动拦住。
    /// </summary>
    /// <returns>配置里出现的端口。</returns>
    private List<int> ReadConfiguredPorts()
    {
        var ports = new List<int>();
        foreach (var fileName in new[] { "appsettings.json", "appsettings.Production.json" })
        {
            var path = Path.Combine(_appDir, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(
                    File.ReadAllText(path),
                    new System.Text.Json.JsonDocumentOptions
                    {
                        CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });

                CollectPorts(document.RootElement, ports);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException)
            {
                // 配置文件坏了由后端自己报（它有一整套错误提示），壳这边忽略即可
            }
        }

        return ports;
    }

    private static void CollectPorts(System.Text.Json.JsonElement root, List<int> ports)
    {
        foreach (var key in new[] { "urls", "Urls" })
        {
            if (root.TryGetProperty(key, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                AddPortFromUrl(value.GetString(), ports);
            }
        }

        if (!root.TryGetProperty("Kestrel", out var kestrel)
            || !kestrel.TryGetProperty("Endpoints", out var endpoints)
            || endpoints.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return;
        }

        foreach (var endpoint in endpoints.EnumerateObject())
        {
            if (endpoint.Value.ValueKind == System.Text.Json.JsonValueKind.Object
                && endpoint.Value.TryGetProperty("Url", out var url)
                && url.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                AddPortFromUrl(url.GetString(), ports);
            }
        }
    }

    private static void AddPortFromUrl(string? url, List<int> ports)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(url, ":([0-9]{2,5})"))
        {
            if (int.TryParse(match.Groups[1].Value, out var port) && port > 0 && port < 65536 && !ports.Contains(port))
            {
                ports.Add(port);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_process is { } process)
        {
            try
            {
                if (!process.HasExited)
                {
                    // 后端可能有在途抓取：整棵进程树一起收，避免留下孤儿子进程（渲染用的 node/浏览器）
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(8000);
                }
            }
            catch
            {
                // 收尾失败不该再往上抛：窗口已经在关了
            }
            finally
            {
                process.Dispose();
                _process = null;
            }
        }

        _logWriter?.Dispose();
        _logWriter = null;

        // 关掉 Job 句柄：即便上面的 Kill 没生效（进程树里有权限异常的孙进程），这里还会再收一次
        _job?.Dispose();
        _job = null;
    }

    private string? LocateBackendExe()
    {
        var sameDir = Path.Combine(_appDir, BackendExeName);
        if (File.Exists(sameDir))
        {
            return sameDir;
        }

        var parent = Directory.GetParent(_appDir)?.FullName;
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

    private void StartBackend(string exePath)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            _logWriter = new StreamWriter(
                Path.Combine(LogDirectory, "desktop-backend.log"),
                append: true)
            {
                AutoFlush = true,
            };
            _logWriter.WriteLine();
            _logWriter.WriteLine($"===== {DateTimeOffset.Now:O} 桌面壳启动后端 =====");
        }
        catch
        {
            // 日志写不了不该挡住启动：后端自己也有滚动文件日志
            _logWriter = null;
        }

        var startInfo = new ProcessStartInfo(exePath)
        {
            // 工作目录必须是后端所在目录：crawler_data 是相对路径，跟着工作目录走
            WorkingDirectory = _appDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,

            // 后端自己把控制台编码设成了 UTF-8；这里不显式指定的话，重定向按系统 ANSI 解码，
            // 日志文件里的中文就全是乱码（排障时最需要的往往正是那几行中文提示）
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };

        // 端口由壳显式指定，别让后端按自己的 appsettings 走默认 5000：
        // 修前就是这里没传 --urls，壳在 5180 上等一个永远不存在的 /health。
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add($"http://127.0.0.1:{_port}");

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendBackendLine(e.Data);
        process.ErrorDataReceived += (_, e) => AppendBackendLine(e.Data);

        // 先建 Job 再起进程：壳被任务管理器强杀时，后端跟着结束，不留孤儿占着 5180
        _job ??= BackendJob.TryCreate();

        process.Start();
        _job?.Assign(process);

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        _process = process;
    }

    private void AppendBackendLine(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }

        try
        {
            _logWriter?.WriteLine(line);
        }
        catch
        {
            // 写日志失败不影响后端运行
        }
    }
}
