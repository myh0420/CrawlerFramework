using System.Runtime.InteropServices;

namespace CrawlerFramework.CrawlerDesktop;

/// <summary>
/// 桌面壳入口。壳自己不起 Web 服务，只负责拉起 <c>CrawlerMonitor.exe</c> 并把界面嵌进窗口。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 单实例锁。用 <c>Local\</c> 前缀：同一用户会话内只允许一个窗口，
    /// 不跨会话（远程桌面另开一个会话是另一回事，不该互相拦住）。
    /// </summary>
    private const string SingleInstanceMutexName = @"Local\CrawlerFramework.Desktop";

    /// <summary>主窗体标题，用来找回已经打开的那个窗口。</summary>
    private const string MainWindowTitle = "CrawlerFramework";

    private const int SwRestore = 9;

    /// <summary>应用主入口。</summary>
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            // 再次双击时不留一个卡在后台等点确认的进程：能找回已有窗口就直接把它拉到前面，
            // 找不回来（比如还在启动中）才给一句提示
            if (!ActivateExistingWindow())
            {
                MessageBox.Show(
                    "CrawlerFramework 桌面窗口已经打开了，请用任务栏里那个。",
                    MainWindowTitle,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            return;
        }

        ApplicationConfiguration.Initialize();

        // 未处理异常不能静默消失：桌面壳崩了就是「点了没反应」，必须给出原因并留下记录
        Application.ThreadException += (_, e) => ReportFatal(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportFatal(e.ExceptionObject as Exception);

        Application.Run(new MainForm());

        GC.KeepAlive(mutex);
    }

    private static bool ActivateExistingWindow()
    {
        var handle = FindWindow(null, MainWindowTitle);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        // 从托盘最小化状态恢复时要先 ShowWindow，光 SetForegroundWindow 不顶用
        ShowWindow(handle, SwRestore);
        return SetForegroundWindow(handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);


    private static void ReportFatal(Exception? exception)
    {
        if (exception is null)
        {
            return;
        }

        try
        {
            var logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(logDirectory);
            File.AppendAllText(
                Path.Combine(logDirectory, "desktop-crash.log"),
                $"[{DateTimeOffset.Now:O}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // 写日志本身失败时不再套一层异常：下面还有弹窗
        }

        MessageBox.Show(
            "桌面窗口遇到未处理的异常：" + Environment.NewLine + Environment.NewLine + exception.Message,
            "CrawlerFramework",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
