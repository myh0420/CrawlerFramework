# 桌面壳的 DPI 身份（第 144 项补的验收口径）。
#
# 为什么需要这个脚本：上一批"真·系统缩放 150%/200% 没验"这条，本机验不了 —— 系统 DPI 只有 96（100%），
# 改缩放要注销。但真正决定"缩放后会不会糊"的不是截图，而是进程的 DPI 感知级别：
#   SystemAware(1)  —— 系统先按 96 DPI 画好位图，再整体拉伸，缩放越大越糊；
#   PerMonitorAware(2) / PerMonitorV2(-4) —— 窗口按逻辑像素重排，由系统按实际 DPI 栅格化。
# 所以这里验「进程真的是 PerMonitorV2 吗」，并把这个结论与"没验真观感"分开写。
#
# 用法：
#   $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=9222'
#   Start-Process <ShellExe> -WorkingDirectory <ShellDir>
#   .\shell-dpi-identity.ps1 -CdpPort 9222
param(
    [int]$CdpPort = 9222,
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [string]$ShellExe,
    [string]$ShellWorkDir
)

. "$PSScriptRoot\cdp-lib.ps1"

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class DpiIdentity144 {
  [DllImport("shcore.dll")] public static extern int GetProcessDpiAwareness(IntPtr hProcess, out int awareness);
  [DllImport("user32.dll")] public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
}
'@ -ErrorAction SilentlyContinue

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

if ($ShellExe) {
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$CdpPort"
    Start-Process -FilePath $ShellExe -WorkingDirectory $ShellWorkDir | Out-Null
    Start-Sleep -Seconds 12
}

$session = Connect-CdpSession -Port $CdpPort -TimeoutSeconds 40 -UrlLike "$Base*"

try {
    $ver = Send-Cdp $session 'Browser.getVersion' @{}
    $prod = $ver.result.product
    $ua = $ver.result.userAgent
    $edg = if ($ua -match 'Edg/([0-9.]+)') { $matches[1] } else { '(UA 里没有 Edg/x)' }

    '--- 内核版本 ---'
    "product  = $prod"
    "UA 里的 Edg/ = $edg"

    $shellProc = Get-Process -Name 'CrawlerDesktop' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $shellProc) { throw '找不到 CrawlerDesktop 进程' }
    $hwnd = $shellProc.MainWindowHandle

    $awareness = 0
    [void][DpiIdentity144]::GetProcessDpiAwareness($shellProc.Handle, [ref]$awareness)
    # 注意：这里必须查「壳那个窗口」的上下文。GetThreadDpiAwarenessContext() 查的是本脚本自己
    # 那个线程，之前在 144 项里就因此误判过一次（PowerShell 是 Unaware，壳是 PerMonitor）。
    $ctx = [DpiIdentity144]::GetWindowDpiAwarenessContext($hwnd)
    $isV2 = [DpiIdentity144]::AreDpiAwarenessContextsEqual($ctx, [IntPtr]::new(-4))
    $winDpi = [DpiIdentity144]::GetDpiForWindow($hwnd)
    $sysDpi = [DpiIdentity144]::GetDpiForSystem()

    $name = switch ([int]$awareness) {
        0 { 'Unaware（会被系统整体拉伸，缩放后最糊）' }
        1 { 'SystemAware（位图拉伸，缩放后发虚）' }
        2 { 'PerMonitorAware（按显示器 DPI 重排）' }
        default { "未知($awareness)" }
    }

    '--- DPI 身份 ---'
    "GetProcessDpiAwareness = $awareness  ->  $name"
    "窗口上下文是否 PerMonitorV2 = $isV2（ctx=$($ctx.ToInt64())）"
    "GetDpiForWindow = $winDpi ($([math]::Round($winDpi / 96 * 100))%)   GetDpiForSystem = $sysDpi ($([math]::Round($sysDpi / 96 * 100))%)"

    $dpr = Invoke-CdpEval $session 'String(window.devicePixelRatio)'
    "页面 devicePixelRatio = $dpr"

    Test-E2eAssertion $session '壳进程的 DPI 感知是 PerMonitor（不是 SystemAware/Unaware）' (
        [int]$awareness -eq 2) "awareness=$awareness"
    Test-E2eAssertion $session '壳用的是 PerMonitorV2 上下文（缩放时不走位图拉伸）' $isV2 "isV2=$isV2"
    Test-E2eAssertion $session '本机窗口 DPI 确实是 96（100%，所以真系统缩放本机做不出来）' (
        [int]$winDpi -eq 96) "winDpi=$winDpi"

    Write-E2eSummary $session -OutDir $OutDir -Name 'shell-dpi-identity'
}
finally {
    try { $session.Client.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, 'bye', [Threading.CancellationToken]::None).Wait(2000) | Out-Null } catch { }
}
