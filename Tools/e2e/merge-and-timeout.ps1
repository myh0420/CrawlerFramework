# 两件在真页面上才验得清的事（第 143 项补的验收口径）。
#
# 一、同一个 URL 先成功、再失败：表里必须还是一行，状态改判为失败，而先到那次的类型与大小不能被后来的
#     空值抹掉。141/142 之前这个只能靠单测构造，这里是真页面、真 DOM。
# 二、静默断的感知时间到底由谁决定：默认 30 s（对应实测 29.8 s）。这里另建一条 serverTimeout=8 s 的连接，
#     同一个挂起场景下如果感知降到 ~8 s，就说明那个数字是 serverTimeout 打的。
#
# 用法：
#   .\merge-and-timeout.ps1 -BackendPid (Get-Process CrawlerMonitor).Id
param(
    [int]$Port = 9345,
    [Parameter(Mandatory = $true)][int]$BackendPid,
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [int[]]$TimeoutMatrix = @(8000, 15000, 25000),
    [string]$ChromePath
)

. "$PSScriptRoot\cdp-lib.ps1"

Add-Type -TypeDefinition @'
using System;using System.Runtime.InteropServices;
public class SuspendProbeMerge {
  [DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr h);
  [DllImport("ntdll.dll")] public static extern int NtResumeProcess(IntPtr h);
}
'@ -ErrorAction SilentlyContinue

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$profile = Join-Path $env:TEMP "cdp-$Port"
if (Test-Path -LiteralPath $profile) { cmd /c "rd /s /q `"$profile`"" }

$session = Start-E2eBrowser -Port $Port -ChromePath $ChromePath
"浏览器：$($session.Chrome)"
$proc = Get-Process -Id $BackendPid
$h = $proc.Handle
$resumed = $false

try {
    Open-E2ePage $session "$Base/" -WarmSeconds 8

    $js4 = @'
(() => {
  const sel = 'tr[data-url="http://probe.local/same"]';
  updateUrlList({ url: 'http://probe.local/same', isSuccess: true, contentType: 'text/html', contentLength: 12345 });
  const afterOk = document.querySelector(sel) ? [...document.querySelector(sel).children].map(c => c.textContent) : null;
  updateUrlList({ url: 'http://probe.local/same', isSuccess: false });
  const afterFail = document.querySelector(sel) ? [...document.querySelector(sel).children].map(c => c.textContent) : null;
  return JSON.stringify({ rowsForThatUrl: document.querySelectorAll(sel).length, afterOk, afterFail });
})()
'@
    $r4 = Invoke-CdpEval $session $js4 | ConvertFrom-Json
    $null = Save-CdpScreenshot $session (Join-Path $OutDir 'merge-ok-then-fail.png')

    "同一 URL 行数 = $($r4.rowsForThatUrl)；成功时：$($r4.afterOk -join ' | ')；失败后：$($r4.afterFail -join ' | ')"

    Test-E2eAssertion $session '同一 URL 只占一行' ($r4.rowsForThatUrl -eq 1) "rows=$($r4.rowsForThatUrl)"
    Test-E2eAssertion $session '第一枪是成功 + 12.06 KB' (
        $r4.afterOk[1] -eq '成功' -and $r4.afterOk[3] -eq '12.06 KB') "cell1=$($r4.afterOk[1]) cell3=$($r4.afterOk[3])"
    Test-E2eAssertion $session '第二枪失败后状态改判为失败' ($r4.afterFail[1] -eq '失败') "cell1=$($r4.afterFail[1])"
    Test-E2eAssertion $session '第二枪没带 contentLength，旧大小保留' ($r4.afterFail[3] -eq '12.06 KB') "cell3=$($r4.afterFail[3])"
    Test-E2eAssertion $session '第二枪没带 contentType，旧类型保留' ($r4.afterFail[2] -eq 'text/html') "cell2=$($r4.afterFail[2])"

    # 多个 serverTimeout 点各测一次：只测 8 s 与默认 30 s 两点，只能说「这个数字是它打的」，
    # 说不了「感知 ≈ serverTimeout」这条线性关系。默认给 8/15/25 三个点。
    foreach ($ms in $TimeoutMatrix) {
        $js1 = @"
(() => {
  window.__tp = { started: Date.now(), connected: 0, closed: 0 };
  const c = new signalR.HubConnectionBuilder().withUrl('/crawlerHub').withServerTimeout($ms).build();
  window.__cp = c;
  c.onclose(() => { window.__tp.closed = Date.now(); });
  c.start().then(() => { window.__tp.connected = Date.now(); }).catch(e => { window.__tp.err = String(e); });
  return 'starting';
})()
"@
        Invoke-CdpEval $session $js1 | Out-Null

        $connected = $false
        $st = $null
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 250
            $st = Invoke-CdpEval $session 'JSON.stringify(window.__tp || {})' | ConvertFrom-Json
            if ($st.connected) { $connected = $true; break }
        }
        if (-not $connected) { throw "serverTimeout=$ms 那条连接没连上：$($st | ConvertTo-Json -Compress)" }

        $suspendAtJs = [double](Invoke-CdpEval $session 'Date.now()')
        [void][SuspendProbeMerge]::NtSuspendProcess($h)

        $closedAt = 0
        $waitStart = Get-Date
        $limit = [math]::Ceiling($ms / 1000) + 20
        while (((Get-Date) - $waitStart).TotalSeconds -lt $limit) {
            Start-Sleep -Milliseconds 200
            $closedAt = [double](Invoke-CdpEval $session 'String((window.__tp||{}).closed || 0)')
            if ($closedAt -gt 0) { break }
        }
        $perceived = if ($closedAt -gt 0) { [math]::Round(($closedAt - $suspendAtJs) / 1000, 1) } else { -1 }

        [void][SuspendProbeMerge]::NtResumeProcess($h)

        $expect = [math]::Round($ms / 1000, 1)
        "serverTimeout=$ms ms 的静默断感知 = $perceived s（期望 ≈ $expect s）"
        Test-E2eAssertion $session "serverTimeout=$expect s 时感知 ≈ $expect s（±4 s）" (
            $perceived -ge ($expect - 2) -and $perceived -le ($expect + 4)) "感知 $perceived s"

        # 让上一条连接先恢复，再测下一个点，避免同时挂起两条互不干扰
        Start-Sleep -Seconds 3
    }
    $resumed = $true

    Write-E2eSummary $session -OutDir $OutDir -Name "merge-and-timeout-$Port"
}
finally {
    if (-not $resumed) { try { [void][SuspendProbeMerge]::NtResumeProcess($h) } catch { } }
    Stop-E2eBrowser $session
}
