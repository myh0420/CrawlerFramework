using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using CrawlerFramework.CrawlerCore.Hosting;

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

    // 端口与"后端在哪"的规则都在 CrawlerCore.Hosting.DesktopBackendLocator（有单测覆盖）：
    // 修前这里是写死的 BaseUrl/Port = 5180，而拉起后端时又没传 --urls，
    // 后端按自己的 appsettings 走到 ASP.NET 默认 5000，壳在 5180 上等一个不存在的 /health。
    private const int HealthTimeoutSeconds = 120;
    private const int HealthPollMilliseconds = 700;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private readonly string _appDir;
    private int _port = DesktopBackendLocator.PreferredPort;
    private Process? _process;
    private StreamWriter? _logWriter;
    private BackendJob? _job;
    private bool _disposed;

    /// <summary>初始化一个后端启动器。</summary>
    /// <param name="appDir">后端所在目录（也是后端的工作目录，<c>crawler_data</c> 落在这里）。</param>
    public BackendLauncher(string appDir) => _appDir = appDir;

    /// <summary>后端所在目录（状态栏/报错时用来说清"到底在找哪儿"）。</summary>
    public string AppDirectory => _appDir;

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

            // ConnectAsync 返回 ValueTask，没有 WaitAsync 重载，先转 Task 再加超时。
            // 250ms 足够：探的是本机回环，正常结果（成功或 RST 拒绝）都在毫秒级返回；
            // 拖到超时说明这个端口在静默丢包，那本来也等于"没人听"，没必要再等下去。
            await client.ConnectAsync("127.0.0.1", port, cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken)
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
        var candidates = DesktopBackendLocator.CandidatePorts(_appDir);
        foreach (var candidate in candidates)
        {
            // 先做 TCP 预检再发 HTTP：端口根本没人监听时，HTTP 探活会白等满 3 秒超时。
            // 实测这台机器上 5000 端口是「静默丢包」而不是"拒绝"，一次 HTTP 探活 2.1 秒，
            // 两个候选叠加就把启动拖慢到 5.7 秒——日志里"桌面壳启动后端"那一行比壳进程
            // 创建晚 5.7 秒，就是这段。TCP 预检上限 250ms，端口没人听时直接跳过。
            if (!await IsPortListeningAsync(candidate, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (await IsBackendHealthyAsync(candidate, cancellationToken).ConfigureAwait(false))
            {
                _port = candidate;
                return $"已连接到运行中的后端（端口 {candidate}）";
            }
        }

        var exePath = DesktopBackendLocator.LocateBackendExe(_appDir);
        if (exePath is null)
        {
            throw new FileNotFoundException(
                $"找不到 {DesktopBackendLocator.BackendExeName}。桌面窗口需要和主程序装在同一个目录树里"
                + "（壳在 desktop 子目录、后端在上一层），或者用环境变量 "
                + $"{DesktopBackendLocator.AppDirectoryEnvironmentVariable} 指到后端目录。" + Environment.NewLine
                + $"当前查找起点：{_appDir}");
        }

        // 端口被别的程序占着时不要硬启：硬启只会得到 "address already in use"，用户看不懂
        _port = DesktopBackendLocator.PreferredPort;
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
