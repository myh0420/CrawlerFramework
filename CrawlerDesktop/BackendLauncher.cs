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
    // 端口与"后端在哪"的规则都在 CrawlerCore.Hosting.DesktopBackendLocator（有单测覆盖）：
    // 修前这里是写死的 BaseUrl/Port = 5180，而拉起后端时又没传 --urls，
    // 后端按自己的 appsettings 走到 ASP.NET 默认 5000，壳在 5180 上等一个不存在的 /health。
    private const int HealthTimeoutSeconds = 120;
    private const int HealthPollMilliseconds = 700;

    // 两条探测规则本身在 CrawlerCore.Hosting.BackendProbe（有单测覆盖），这里只留超时与复用实例。
    // 250ms 足够：探的是本机回环，正常结果（连上或 RST 拒绝）都在毫秒级返回；拖到超时说明这个端口
    // 在静默丢包，那本来也等于"没人听"。
    private static readonly TimeSpan PortProbeTimeout = TimeSpan.FromMilliseconds(250);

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
    public string HealthUrl => this.AppUrl + BackendProbe.HealthPath;

    /// <summary>后端是否由本壳拉起、且仍在运行。</summary>
    public bool OwnsRunningBackend => _process is { HasExited: false };

    /// <summary>日志目录，报错时告诉用户去哪看。</summary>
    public string LogDirectory => Path.Combine(_appDir, "logs");

    /// <summary>端口上是否有东西在监听（不判断是谁）。</summary>
    /// <param name="port">要探测的端口。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>有东西在听返回 true。</returns>
    private static Task<bool> IsPortListeningAsync(int port, CancellationToken cancellationToken)
        => BackendProbe.IsPortListeningAsync(port, PortProbeTimeout, cancellationToken);

    /// <summary>端口上的服务是不是我们自己的后端（认 <c>/health</c> 顶层的 status，而不是只认端口通不通）。</summary>
    /// <param name="port">要探测的端口。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>确认是本产品后端且已就绪返回 true。</returns>
    private static Task<bool> IsBackendHealthyAsync(int port, CancellationToken cancellationToken)
        => BackendProbe.IsBackendHealthyAsync(port, Http, cancellationToken);

    /// <summary>
    /// 保证有一个可用的后端：已在跑就复用，没在跑就拉起并等就绪。
    /// </summary>
    /// <param name="progress">进度文案回调（显示在窗口的覆盖层上）。</param>
    /// <param name="cancellationToken">取消令牌（窗口被关掉时用）。</param>
    /// <returns>一句适合放在状态栏里的结论。</returns>
    /// <remarks>
    /// 编排规则本身在 <see cref="BackendConnector"/>（有单测覆盖）：复用候选的顺序、端口被占的报错、
    /// 超时、进程提前退出这四条分支以前只能靠真机撞，现在都能在测试里驱动。
    /// 这里只负责把真实依赖（探测、拉起进程、系统时钟）接上去。
    /// </remarks>
    public async Task<string> EnsureBackendAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        var connector = new BackendConnector(
            DesktopBackendLocator.CandidatePorts(_appDir),
            DesktopBackendLocator.PreferredPort,
            IsPortListeningAsync,
            IsBackendHealthyAsync,
            (port, _) => Task.FromResult(this.StartBackendForPort(port)),
            TimeSpan.FromSeconds(HealthTimeoutSeconds),
            TimeSpan.FromMilliseconds(HealthPollMilliseconds),
            () => DateTimeOffset.UtcNow,
            (delay, token) => Task.Delay(delay, token));

        var result = await connector
            .EnsureAsync(progress, $"日志见 {this.LogDirectory}。", cancellationToken)
            .ConfigureAwait(false);

        _port = result.Port;
        return result.Message;
    }

    /// <summary>
    /// 定位后端可执行文件并拉起它，返回一个"还在不在、退出码是多少"的句柄。
    /// </summary>
    /// <param name="port">后端监听端口（由编排器定）。</param>
    /// <returns>进程句柄。</returns>
    private IBackendProcessHandle StartBackendForPort(int port)
    {
        // 只在"确实要拉起"时才找 exe：后端已经在跑的时候不该因为 exe 不在就报错
        var exePath = DesktopBackendLocator.LocateBackendExe(_appDir);
        if (exePath is null)
        {
            throw new FileNotFoundException(
                $"找不到 {DesktopBackendLocator.BackendExeName}。桌面窗口需要和主程序装在同一个目录树里"
                + "（壳在 desktop 子目录、后端在上一层），或者用环境变量 "
                + $"{DesktopBackendLocator.AppDirectoryEnvironmentVariable} 指到后端目录。" + Environment.NewLine
                + $"当前查找起点：{_appDir}");
        }

        this.StartBackend(exePath, port);
        return new ProcessHandle(_process!);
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

    private void StartBackend(string exePath, int port)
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
        startInfo.ArgumentList.Add($"http://127.0.0.1:{port}");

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

    /// <summary>把 <see cref="Process"/> 收成编排器要的那个最小视角（还在不在、退出码）。</summary>
    private sealed class ProcessHandle : IBackendProcessHandle
    {
        private readonly Process _process;

        public ProcessHandle(Process process) => _process = process;

        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    // 进程对象已被释放：当作已退出，让编排走那条报错分支而不是崩在这里
                    return true;
                }
            }
        }

        public int ExitCode
        {
            get
            {
                try
                {
                    return _process.ExitCode;
                }
                catch (InvalidOperationException)
                {
                    return -1;
                }
            }
        }
    }
}
