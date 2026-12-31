using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CrawlerFramework.CrawlerDesktop;

/// <summary>
/// 主窗口：内嵌 WebView2 显示监控页，底部状态栏给后端状态，托盘常驻可最小化。
/// </summary>
internal sealed class MainForm : Form
{
    private readonly BackendLauncher _backend;

    /// <summary>Program 在窗口构造之前就发起的后端任务；窗口自己发起时为 <c>null</c>。</summary>
    private readonly Task<string>? _backendTask;
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Label _overlay = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        BackColor = SystemColors.Window,
        ForeColor = SystemColors.ControlText,
        Text = "正在准备…",
    };

    private readonly ToolStripStatusLabel _statusLabel = new() { Text = "正在准备…" };
    private readonly NotifyIcon _tray;
    private bool _backendStartedByShell;
    private bool _closingAllowed;
    private bool _browserOpenedFromTrayHint;
    private string? _profileFallbackReason;

    /// <summary>后端目录是按哪条规则定下来的：环境变量 / 同目录 / 上一层 / 解决方案目录 / 起点。</summary>
    private static string AppDirectorySource { get; set; } = "起点";

    public MainForm()
        : this(launcher: null, backendTask: null)
    {
    }

    /// <summary>
    /// 用 <c>Program</c> 已经发起的那份后端任务构造窗口。
    /// </summary>
    /// <param name="launcher">已经在拉后端的实例；<c>null</c> 表示由窗口自己建。</param>
    /// <param name="backendTask">已经在跑的后端任务；<c>null</c> 表示由窗口自己发起。</param>
    internal MainForm(BackendLauncher? launcher, Task<string>? backendTask)
    {
        var appDirectory = ResolveAppDirectory();
        _backend = launcher ?? new BackendLauncher(appDirectory);
        _backendTask = backendTask;

        Text = "CrawlerFramework";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1024, 700);

        // 首页 .container 上限 1200，加 body 左右各 20 内边距共 1240；
        // 窗口比这窄时按比例缩网页（见 FitZoom），否则底部会一直挂横向滚动条
        ClientSize = new Size(1440, 900);
        _overlay.Font = new Font("Microsoft YaHei UI", 11F);

        // 停靠顺序靠 z-order：Fill 先进，Top/Bottom 后进，覆盖层最后进（盖在网页上）
        Controls.Add(_webView);
        Controls.Add(_overlay);
        Controls.Add(BuildToolStrip());
        Controls.Add(BuildStatusStrip());
        _webView.SizeChanged += (_, _) => _ = CheckPageWidthAsync();

        _tray = BuildTrayIcon();
    }

    /// <summary>这次关闭是「停止服务并退出」，不需要再问。</summary>
    private bool BackendOwnedByShell => _backendStartedByShell && _backend.OwnsRunningBackend;

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        await InitializeAsync().ConfigureAwait(true);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_closingAllowed || !BackendOwnedByShell)
        {
            _backend.Dispose();
            base.OnFormClosing(e);
            return;
        }

        var answer = MessageBox.Show(
            "关闭窗口会停止本地服务，正在进行的抓取会被中断。" + Environment.NewLine + Environment.NewLine +
            "「是」停止服务并退出" + Environment.NewLine +
            "「否」最小化到托盘，服务继续运行" + Environment.NewLine +
            "「取消」什么都不做",
            "CrawlerFramework",
            MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button1);

        if (answer == DialogResult.Cancel)
        {
            e.Cancel = true;

            return;
        }

        if (answer == DialogResult.No)
        {
            e.Cancel = true;
            Hide();
            ShowTrayHintOnce();

            return;
        }

        _closingAllowed = true;
        _backend.Dispose();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _webView.Dispose();
            _backend.Dispose();
        }

        base.Dispose(disposing);
    }

    private static string ResolveAppDirectory()
    {
        // 规则全在 CrawlerCore.Hosting.DesktopBackendLocator 里（有单测覆盖）：
        // 环境变量 → 同目录/上一层 {app}\desktop + {app} → 仓库根下的 CrawlerMonitor 输出（开发形态）。
        var resolution = CrawlerFramework.CrawlerCore.Hosting.DesktopBackendLocator.ResolveAppDirectory(
            AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable(
                CrawlerFramework.CrawlerCore.Hosting.DesktopBackendLocator.AppDirectoryEnvironmentVariable));
        AppDirectorySource = resolution.Source;
        return resolution.Directory;
    }

    // 浏览器缓存（Chromium profile）默认会被 WebView2 放进 %LOCALAPPDATA%：
    // 实测一个用了几次的壳就在系统盘留下 336 个文件、40.85 MB，而且每次启动都在写。
    // 这里指到后端目录旁边（与 crawler_data 同级），程序目录整体搬走时缓存跟着走、删目录即清干净。
    private static string PreferredWebViewDataFolder => Path.Combine(ResolveAppDirectory(), "webview2");

    private static string FallbackWebViewDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrawlerFramework",
        "WebView2");

    /// <summary>
    /// 建好浏览器 profile 目录：优先程序目录，不可写时回退到用户目录并记下原因，
    /// 由状态栏说明——回退后程序是能跑的，不能让它看起来像"内核坏了"。
    /// </summary>
    /// <returns>实际使用的 profile 目录。</returns>
    private string PrepareWebViewDataFolder()
    {
        try
        {
            Directory.CreateDirectory(PreferredWebViewDataFolder);
            return PreferredWebViewDataFolder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var fallback = FallbackWebViewDataFolder;
            Directory.CreateDirectory(fallback);
            _profileFallbackReason = $"程序目录不可写，浏览器缓存回退到 {fallback}（{ex.GetType().Name}）";
            return fallback;
        }
    }

    private void OpenInBrowser(string? url = null)
    {
        var target = string.IsNullOrWhiteSpace(url) ? _backend.AppUrl : url;
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"打开浏览器失败：{ex.Message}" + Environment.NewLine + Environment.NewLine + target,
                "CrawlerFramework",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// 打印当前页。WebView2 默认不弹打印对话框 —— 壳里原来连一个入口都没有，
    /// 想留纸质凭证只能截图、或者「在浏览器打开」同一个地址再按 Ctrl+P。
    /// 这里把工具条、托盘菜单、Ctrl+P 三处都接上，走 WebView2 自带的打印对话框。
    /// </summary>
    private void PrintCurrentPage()
    {
        var core = _webView.CoreWebView2;
        if (core is null)
        {
            MessageBox.Show(
                "页面还没加载完，等监控页出来再打。",
                "打印",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        try
        {
            // WebView2 的打印 API 在 1.0.2903 里是同步的 ShowPrintUI（另有 async 的 PrintToPdfAsync 走无对话框直出 PDF）。
            // Browser = 用户看得见的打印对话框；System = 系统打印面板。
            core.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"没能打开打印对话框：{ex.Message}" + Environment.NewLine + Environment.NewLine
                + "备用办法：工具条的「在浏览器打开」，在系统浏览器里按 Ctrl+P。",
                "打印",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private ToolStrip BuildToolStrip()
    {
        var strip = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 2, 6, 2) };

        var reload = new ToolStripButton("刷新") { ToolTipText = "重新加载监控页" };
        reload.Click += (_, _) =>
        {
            if (_webView.CoreWebView2 is not null)
            {
                _webView.Reload();
            }
        };

        var browser = new ToolStripButton("在浏览器打开") { ToolTipText = "用系统默认浏览器打开同一个服务（桌面与 Web 两个入口共用后端）" };
        browser.Click += (_, _) => OpenInBrowser();

        var print = new ToolStripButton("打印") { ToolTipText = "打印当前页（Ctrl+P 同效），出纸质凭证用" };
        print.Click += (_, _) => PrintCurrentPage();

        var appData = new ToolStripButton("数据目录") { ToolTipText = "打开 crawler_data 所在目录" };
        appData.Click += (_, _) => OpenFolder(Path.Combine(_backend.LogDirectory, ".."));

        var logs = new ToolStripButton("日志目录") { ToolTipText = "打开 logs 目录" };
        logs.Click += (_, _) => OpenFolder(_backend.LogDirectory);

        strip.Items.Add(reload);
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(browser);
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(print);
        strip.Items.Add(new ToolStripSeparator());
        strip.Items.Add(appData);
        strip.Items.Add(logs);

        return strip;
    }

    private StatusStrip BuildStatusStrip()
    {
        var strip = new StatusStrip();
        strip.Items.Add(_statusLabel);

        return strip;
    }

    private NotifyIcon BuildTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开窗口", null, (_, _) => RestoreFromTray());
        menu.Items.Add("在浏览器打开", null, (_, _) => OpenInBrowser());
        menu.Items.Add("打印当前页", null, (_, _) => PrintCurrentPage());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) =>
        {
            _closingAllowed = true;
            Close();
        });

        var icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "CrawlerFramework",
            Visible = true,
            ContextMenuStrip = menu,
        };
        icon.DoubleClick += (_, _) => RestoreFromTray();

        return icon;
    }

    /// <summary>
    /// 启动期间的骨架页：内核一就绪就顶上去，让"界面已经出现"不再取决于后端。
    /// 内联 HTML（<c>NavigateToString</c> 不加载外部资源），配色跟监控页的暗色系一致。
    /// </summary>
    private const string BootSkeletonHtml = @"<!doctype html>
<html lang=""zh-CN""><head><meta charset=""utf-8""><title>CrawlerFramework</title>
<style>
:root{color-scheme:dark}
html,body{height:100%;margin:0}
body{display:flex;align-items:center;justify-content:center;background:#0b1119;
  color:#e6edf3;font-family:'Microsoft YaHei UI','Segoe UI',sans-serif}
.box{text-align:center}
.ring{width:46px;height:46px;margin:0 auto 18px;border-radius:50%;
  border:3px solid rgba(34,211,238,.18);border-top-color:#22d3ee;animation:spin .9s linear infinite}
@keyframes spin{to{transform:rotate(360deg)}}
.t{font-size:15px;letter-spacing:.04em}
.s{margin-top:8px;font-size:12px;color:#7d8b99}
</style></head>
<body><div class=""box"">
<div class=""ring""></div>
<div class=""t"">正在启动本地服务…</div>
<div class=""s"">首次启动需要几秒；之后从托盘恢复会直接复用已在跑的服务</div>
</div></body></html>";

    /// <summary>
    /// 启动链。后端与 WebView2 内核互不依赖，所以并行跑。
    /// <para>
    /// 修前是"内核就绪 → 再拉起后端 → 再设 Source"三段串行，实测用户要盯着覆盖层等 10.8 秒（冷启动 24 秒）。
    /// 打点后看清了两段的真实成本：内核初始化 4~6 秒、后端经壳拉起只要 1.9 秒（自己单独跑 122ms 就报 healthy）。
    /// 串行等于把两段相加，并行只等较长的那一段；内核一就绪就先把骨架页顶上，进一步削掉"眼巴巴等文字"的观感。
    /// </para>
    /// </summary>
    private async Task InitializeAsync()
    {
        var progress = new Progress<string>(text => _overlay.Text = text);

        // 先放后端跑起来，不等内核。EnsureBackendAsync 是 async 方法，异常都在 Task 里，这里不会同步抛出。
        // 必须丢给线程池：直接在 UI 线程上发起的话，方法内部每个 await 的续体都要排回 UI 线程，
        // 而紧接着的 WebView2 初始化正在占着 UI 线程，于是"并行"实际退化成"内核跑完才轮到后端"——
        // 实测后端进程要到 8.6 秒才出现，就是这样被挤住的。
        // _backendTask 非空说明 Program 在建窗口之前就已经把它发出去了，比这里再发早得多。
        var backendTask = _backendTask
            ?? Task.Run(() => _backend.EnsureBackendAsync(progress, CancellationToken.None));

        try
        {
            var dataFolder = this.PrepareWebViewDataFolder();
            var environment = await CoreWebView2Environment.CreateAsync(null, dataFolder).ConfigureAwait(true);
            await _webView.EnsureCoreWebView2Async(environment).ConfigureAwait(true);

            var core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            // Ctrl+P 走 WebView2 自己的浏览器快捷键，落到 ShowPrintUI(Browser)；
            // 关掉它键盘就全被页面吃掉，壳里除了工具条那个按钮再没别的打印入口。
            core.Settings.AreBrowserAcceleratorKeysEnabled = true;
            core.NewWindowRequested += OnNewWindowRequested;
            core.NavigationCompleted += OnNavigationCompleted;
            _webView.ZoomFactor = 1.0;
        }
        catch (Exception ex)
        {
            ShowFailure(
                "WebView2 内核没能初始化。常见原因是系统缺少 Microsoft Edge WebView2 Runtime；"
                + $"另一个可能是浏览器缓存目录不可用（当前指向 {PreferredWebViewDataFolder}）。",
                ex);

            // 后端这时候可能已经在拉起了：等它一次，别留下未观察的任务异常和没人管的进程
            try
            {
                await backendTask.ConfigureAwait(true);
            }
            catch
            {
                // 已经在报 WebView2 的错了，后端这条不再重复报
            }

            return;
        }

        // 内核就绪 → 立刻把骨架页顶上去。它是内联 HTML，不依赖后端，所以界面出现不再被后端拖住。
        try
        {
            _webView.CoreWebView2.NavigateToString(BootSkeletonHtml);
            _webView.Visible = true;
            _overlay.Visible = false;
        }
        catch (Exception ex)
        {
            LogShell("骨架页加载失败（不影响后续加载真实页面）：" + ex.Message);
        }

        try
        {
            var result = await backendTask.ConfigureAwait(true);
            _backendStartedByShell = _backend.OwnsRunningBackend;
            _statusLabel.Text = _profileFallbackReason is null
                ? result
                : result + " · " + _profileFallbackReason;
            _statusLabel.ToolTipText = _profileFallbackReason ?? string.Empty;
            _webView.Source = new Uri(_backend.AppUrl);
            _webView.Visible = true;
            _overlay.Visible = false;
        }
        catch (Exception ex)
        {
            ShowFailure("没能连上本地服务。", ex);
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // 页面里的 target=_blank 走系统浏览器：在壳里开第二个 WebView 没有意义
        e.Handled = true;
        OpenInBrowser(e.Uri);
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            return;
        }

        try
        {
            // 首页图表在首次渲染时按当时视口宽度把 canvas 定死，
            // 页面加载完补一次 resize，让它按窗口实际宽度重算
            await Task.Delay(250);
            await _webView.CoreWebView2.ExecuteScriptAsync("window.dispatchEvent(new Event('resize'));");
            await CheckPageWidthAsync();
        }
        catch
        {
            // 注入失败不影响使用：最多留下一条横向滚动条
        }
    }

    /// <summary>
    /// 记一行页面宽度日志：scrollWidth 大于 innerWidth 就说明监控页又出了横向滚动条。
    /// 只观察不改布局 —— 溢出根因在页面 CSS，壳里去缩放网页只会让字变小还治不好。
    /// </summary>
    private const string OverflowProbeScript =
        "JSON.stringify([document.documentElement.scrollWidth, window.innerWidth])";

    private async Task CheckPageWidthAsync()
    {
        var core = _webView.CoreWebView2;
        if (core is null)
        {
            return;
        }

        try
        {
            await Task.Delay(150);
            var json = await core.ExecuteScriptAsync(OverflowProbeScript);
            var parts = json?.Trim().Trim('"').Trim('[', ']').Split(',');
            if (parts is null || parts.Length != 2)
            {
                return;
            }

            var overflow = double.TryParse(parts[0], out var scrollWidth) &&
                double.TryParse(parts[1], out var innerWidth) &&
                scrollWidth > innerWidth + 1;
            LogShell($"页面宽度 scrollWidth={parts[0]}, innerWidth={parts[1]}, 横向溢出={(overflow ? "是" : "否")}");
        }
        catch (Exception ex)
        {
            LogShell("页面宽度检查失败：" + ex.Message);
        }
    }

    private void LogShell(string message)
    {
        try
        {
            Directory.CreateDirectory(_backend.LogDirectory);
            File.AppendAllText(
                Path.Combine(_backend.LogDirectory, "desktop-shell.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响界面
        }
    }

    private void ShowFailure(string headline, Exception exception)
    {
        _statusLabel.Text = "启动失败";
        _overlay.Text =
            headline + Environment.NewLine + Environment.NewLine +
            exception.Message + Environment.NewLine + Environment.NewLine +
            "可以点击上方「在浏览器打开」改用浏览器方式（后端若是被本窗口拉起的，失败时已经退出）。" + Environment.NewLine +
            "日志目录：" + _backend.LogDirectory;
        _overlay.Visible = true;
        _overlay.BringToFront();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ShowTrayHintOnce()
    {
        if (_browserOpenedFromTrayHint)
        {
            return;
        }

        _browserOpenedFromTrayHint = true;
        _tray.ShowBalloonTip(
            4000,
            "CrawlerFramework 仍在运行",
            "服务继续在后台跑。双击托盘图标可以重新打开窗口。",
            ToolTipIcon.Info);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full))
            {
                MessageBox.Show($"目录还不存在：{full}", "CrawlerFramework", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return;
            }

            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开目录失败：{ex.Message}", "CrawlerFramework", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
