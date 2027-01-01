# 桌面壳（WPF + WebView2）里的同一批断言。
#
# 壳不是浏览器进程：要么用 UI 自动化点，要么让它自己开 CDP。这里走后者 ——
# 起壳前把 WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS 设成 --remote-debugging-port=<port>，
# WebView2 会把这个参数透传给内核。注意必须让子进程继承到这个环境变量，
# 否则壳起来了但 9222 一直没人应答。
#
# 用法：
#   $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=9222'
#   Start-Process <ShellExe> -WorkingDirectory <ShellDir>
#   .\shell-probe.ps1 -CdpPort 9222
param(
    [int]$CdpPort = 9222,
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [string]$ShellExe,
    [string]$ShellWorkDir
)

. "$PSScriptRoot\cdp-lib.ps1"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$session = $null

try {
    # 没给 CDP 就自己起壳（起壳前设好调试参数，并把 shell 的 stdout 丢掉）
    if ($ShellExe) {
        if (-not $ShellWorkDir) { $ShellWorkDir = Split-Path -Parent $ShellExe }
        $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$CdpPort"
        Start-Process -FilePath $ShellExe -WorkingDirectory $ShellWorkDir | Out-Null
        Start-Sleep -Seconds 12
    }

    $session = Connect-CdpSession -Port $CdpPort -TimeoutSeconds 30 -UrlLike "$Base*"
    "连上：$($session.Title) / $($session.PageUrl)"

    Send-Cdp $session 'Runtime.enable' @{} | Out-Null

    $readJs = @'
(() => {
  const g = id => document.getElementById(id);
  const b = id => { const e = g(id); return e ? { disabled: e.disabled, title: e.title } : null; };
  const fill = g('progressFill');
  const link = g('linkState');
  return JSON.stringify({
    hasConsoleState: typeof ConsoleState,
    statusNameOf2: typeof ConsoleState === 'object' ? ConsoleState.statusName(2) : null,
    hasInlineMatrix: typeof controlAvailability !== 'undefined',
    dpr: window.devicePixelRatio,
    link: link ? link.dataset.state : null,
    linkText: link ? link.textContent : null,
    status: g('statusText') ? g('statusText').textContent : null,
    buttons: { start: b('btnStart'), pause: b('btnPause'), resume: b('btnResume'), stop: b('btnStop') },
    progress: fill ? { state: fill.dataset.state, width: fill.style.width } : null,
    progressLabel: g('progressState') ? g('progressState').textContent : null,
    skin: document.documentElement.getAttribute('data-skin') || 'cyan'
  });
})()
'@
    $d = (Invoke-CdpEval $session $readJs) | ConvertFrom-Json
    $shot = Save-CdpScreenshot $session (Join-Path $OutDir "shell-$($d.skin).png")

    "skin=$($d.skin) dpr=$($d.dpr) status=$($d.status) link=$($d.link)/$($d.linkText)"
    "progress=$($d.progress.state) $($d.progress.width) label=$($d.progressLabel)"
    "截图：$shot"

    Test-E2eAssertion $session '壳里加载的是同一份 console-state.js' ($d.hasConsoleState -eq 'object') "typeof=$($d.hasConsoleState)"
    Test-E2eAssertion $session '壳里没有旧的内联矩阵' ($d.hasInlineMatrix -eq $false) "typeof controlAvailability=$($d.hasInlineMatrix)"
    Test-E2eAssertion $session '壳里连接徽标在线' ($d.link -eq 'online') "link=$($d.link)/$($d.linkText)"
    Test-E2eAssertion $session '壳里按钮矩阵与状态一致' (
        ($d.buttons.start.disabled -eq ($d.status -like '*运行中*' -or $d.status -like '*已暂停*'))) (
        "status=$($d.status) start.disabled=$($d.buttons.start.disabled) stop.disabled=$($d.buttons.stop.disabled)")
    Test-E2eAssertion $session '壳里进度条处于四态之一' ($d.progress.state -in @('idle', 'running', 'paused', 'done')) "state=$($d.progress.state)"
    Test-E2eAssertion $session '壳里能正常截图（渲染没塌）' ($shot -and (Test-Path -LiteralPath $shot) -and (Get-Item -LiteralPath $shot).Length -gt 5000) (
        "size=$((Get-Item -LiteralPath $shot).Length) B")

    Write-E2eSummary $session -OutDir $OutDir -Name "shell-$CdpPort"
}
finally {
    # 只关 CDP 连接，不杀壳：壳是用户可见的窗口，杀不杀由人决定
    if ($session) {
        try { $session.Client.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, 'bye', [Threading.CancellationToken]::None).Wait(2000) | Out-Null } catch { }
    }
}
