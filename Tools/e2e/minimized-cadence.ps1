# 窗口最小化（收进托盘）时，那个"5 秒再连"还在不在（第 144 项补的验收口径）。
#
# 上一批验到：档位耗尽后每 5 秒重试一次。但那是窗口正常显示的情况下。
# Chromium 对隐藏页面会做定时器降频（IntensiveWakeUpThrottling，约 1 次/分钟），
# 如果 WebView2 在窗口最小化时把页面标成 hidden，这个 5 秒就可能悄悄变成 60 秒 ——
# 用户把窗口收进托盘、服务重启，回来时界面可能已经"断了很久还写着 5 秒后再试"。
#
# 本脚本：注入徽标钩子 → 最小化壳窗口 → 读 visibilityState → 杀后端 → 观察重试节拍。
#
# 用法：
#   .\minimized-cadence.ps1 -BackendPid (Get-Process CrawlerMonitor).Id `
#       -BackendExe ..\..\deploy\installer\publish\CrawlerMonitor.exe `
#       -BackendWorkDir ..\..\deploy\installer\publish
param(
    [int]$CdpPort = 9222,
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [Parameter(Mandatory = $true)][int]$BackendPid,
    [Parameter(Mandatory = $true)][string]$BackendExe,
    [Parameter(Mandatory = $true)][string]$BackendWorkDir,
    [int]$ObserveSeconds = 100
)

. "$PSScriptRoot\cdp-lib.ps1"

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class WinMin144 {
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
}
'@ -ErrorAction SilentlyContinue

$SW_MINIMIZE = 6
$SW_RESTORE = 9

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$hook = @'
(function () {
  window.__linkTs = [];
  document.addEventListener('DOMContentLoaded', function () {
    var e = document.getElementById('linkState');
    if (!e) { return; }
    window.__linkTs.push([Date.now(), e.dataset.state || '', e.textContent || '', document.visibilityState]);
    new MutationObserver(function () {
      window.__linkTs.push([Date.now(), e.dataset.state || '', e.textContent || '', document.visibilityState]);
    }).observe(e, { attributes: true, childList: true, characterData: true, subtree: true });
  });
})();
'@

$session = Connect-CdpSession -Port $CdpPort -TimeoutSeconds 40 -UrlLike "$Base*"
$shellProc = Get-Process -Name 'CrawlerDesktop' -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $shellProc) { throw '找不到 CrawlerDesktop 进程' }
$hwnd = $shellProc.MainWindowHandle
$restored = $false
$restartedBackend = $null

try {
    Send-Cdp $session 'Page.enable' @{} | Out-Null
    Send-Cdp $session 'Page.addScriptToEvaluateOnNewDocument' @{ source = $hook } | Out-Null
    Send-Cdp $session 'Page.reload' @{} | Out-Null
    Start-Sleep -Seconds 9

    $before = Invoke-CdpEval $session 'JSON.stringify({ link: window.__linkTs || [], vis: document.visibilityState, hidden: document.hidden })' | ConvertFrom-Json
    "最小化前：visibilityState=$($before.vis) hidden=$($before.hidden) 徽标=$(@($before.link)[-1][1])"

    [void][WinMin144]::ShowWindow($hwnd, $SW_MINIMIZE)
    Start-Sleep -Seconds 3
    $min = Invoke-CdpEval $session 'JSON.stringify({ vis: document.visibilityState, hidden: document.hidden, dpr: window.devicePixelRatio })' | ConvertFrom-Json
    "最小化后：visibilityState=$($min.vis) hidden=$($min.hidden) dpr=$($min.dpr)（IsIconic=$( [WinMin144]::IsIconic($hwnd) ))"

    Stop-Process -Id $BackendPid -Force
    $killAt = [double](Invoke-CdpEval $session 'Date.now()')
    "已杀后端 pid=$BackendPid，最小化状态下观察 $ObserveSeconds 秒"

    Start-Sleep -Seconds $ObserveSeconds

    $after = Invoke-CdpEval $session 'JSON.stringify({ link: window.__linkTs || [], vis: document.visibilityState })' | ConvertFrom-Json
    $mark = @($after.link | ForEach-Object { [pscustomobject]@{ at = ([double]$_[0] - $killAt) / 1000; state = $_[1] } })
    $offlineMarks = @($mark | Where-Object { $_.state -eq 'offline' })
    $firstOffline = if ($offlineMarks.Count -gt 0) { [math]::Round($offlineMarks[0].at, 1) } else { -1 }
    $gaps = @()
    for ($i = 1; $i -lt $offlineMarks.Count; $i++) {
        $gaps += [math]::Round($offlineMarks[$i].at - $offlineMarks[$i - 1].at, 1)
    }

    $null = Save-CdpScreenshot $session (Join-Path $OutDir 'minimized-exhaust.png') -ErrorAction SilentlyContinue

    [void][WinMin144]::ShowWindow($hwnd, $SW_RESTORE)
    $restored = $true

    "最小化态下的徽标轨迹：$((@($mark) | ForEach-Object { "$([math]::Round($_.at,1))s:$($_.state)" }) -join ' -> ')"
    "首次落 offline = $firstOffline s；之后的间隔（秒）：$($gaps -join ' / ')"

    $tail = if ($gaps.Count -ge 3) { $gaps[($gaps.Count - 3)..($gaps.Count - 1)] } else { $gaps }
    $tailOk = ($tail.Count -ge 1) -and (@($tail | Where-Object { $_ -ge 4.5 -and $_ -le 6.5 }).Count -eq $tail.Count)

    Test-E2eAssertion $session '最小化后页面确实被标成 hidden（否则这条验的就不是"隐藏页面"）' (
        $min.hidden -eq $true) "visibilityState=$($min.vis)"
    Test-E2eAssertion $session '最小化状态下重连档位仍走完（≈62 s 落 offline）' (
        $firstOffline -ge 55 -and $firstOffline -le 90) "首次 offline $firstOffline s"
    Test-E2eAssertion $session '最小化状态下"5 秒再试"没有被降频' $tailOk "末段间隔=$($tail -join ',')"

    $restartedBackend = Start-Process -FilePath $BackendExe -WorkingDirectory $BackendWorkDir -PassThru `
        -Environment @{ ASPNETCORE_URLS = $Base; ASPNETCORE_ENVIRONMENT = 'Production' } `
        -RedirectStandardOutput (Join-Path $OutDir 'backend-min.log') `
        -RedirectStandardError (Join-Path $OutDir 'backend-min.err.log')
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 500
        try { Invoke-RestMethod "$Base/health" -TimeoutSec 2 | Out-Null; break } catch { }
    }
    "后端已起回 pid=$($restartedBackend.Id)"

    Write-E2eSummary $session -OutDir $OutDir -Name 'minimized-cadence'
}
finally {
    if (-not $restored) { try { [void][WinMin144]::ShowWindow($hwnd, $SW_RESTORE) } catch { } }
    try { $session.Client.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, 'bye', [Threading.CancellationToken]::None).Wait(2000) | Out-Null } catch { }
}
