# 断线之后的重连节拍（第 143 项补的验收口径）。
#
# 要答两个问题：自动重连是不是按 [0,2000,5000,10000,15000,30000] 一路退避？档位用完之后，
# 页面是不是真的每 5 秒再试一次（也就是 onclose 里那条定时器）？
#
# 观测点选在链接徽标 #linkState 的 data-state 变化上，不选 WebSocket：
# SignalR 每次重连先走 HTTP negotiate， negotiate 失败就根本不会建 WebSocket，
# 所以 WebSocket 钩子只能抓到首连 —— 这一点在 143 项里踩过一次。
#
# 用法：
#   .\reconnect-cadence.ps1 -BackendPid (Get-Process CrawlerMonitor).Id `
#       -BackendExe ..\..\deploy\installer\publish\CrawlerMonitor.exe `
#       -BackendWorkDir ..\..\deploy\installer\publish
param(
    [int]$Port = 9346,
    [Parameter(Mandatory = $true)][int]$BackendPid,
    [Parameter(Mandatory = $true)][string]$BackendExe,
    [Parameter(Mandatory = $true)][string]$BackendWorkDir,
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [int]$ObserveSeconds = 100
)

. "$PSScriptRoot\cdp-lib.ps1"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$profile = Join-Path $env:TEMP "cdp-$Port"
if (Test-Path -LiteralPath $profile) { cmd /c "rd /s /q `"$profile`"" }

$hook = @'
(function () {
  window.__linkTs = [];
  document.addEventListener('DOMContentLoaded', function () {
    var e = document.getElementById('linkState');
    if (!e) { return; }
    window.__linkTs.push([Date.now(), e.dataset.state || '', e.textContent || '']);
    new MutationObserver(function () {
      window.__linkTs.push([Date.now(), e.dataset.state || '', e.textContent || '']);
    }).observe(e, { attributes: true, childList: true, characterData: true, subtree: true });
  });
})();
'@

$session = Start-E2eBrowser -Port $Port
$restarted = $null

try {
    Send-Cdp $session 'Page.enable' @{} | Out-Null
    Send-Cdp $session 'Page.addScriptToEvaluateOnNewDocument' @{ source = $hook } | Out-Null
    Open-E2ePage $session "$Base/" -WarmSeconds 9

    $boot = Invoke-CdpEval $session 'JSON.stringify(window.__linkTs || [])' | ConvertFrom-Json
    "加载后徽标：$(@($boot)[-1][1]) / $(@($boot)[-1][2])"
    if (@($boot).Count -lt 1) { throw '徽标钩子没抓到初始状态' }

    Stop-Process -Id $BackendPid -Force
    $killAt = [double](Invoke-CdpEval $session 'Date.now()')
    "已杀掉后端 pid=$BackendPid（不重启），观察 $ObserveSeconds 秒"

    Start-Sleep -Seconds $ObserveSeconds

    $after = Invoke-CdpEval $session 'JSON.stringify(window.__linkTs || [])' | ConvertFrom-Json
    $mark = @($after | ForEach-Object { [pscustomobject]@{ at = ([double]$_[0] - $killAt) / 1000; state = $_[1] } })
    $offlineMarks = @($mark | Where-Object { $_.state -eq 'offline' })
    $firstOffline = if ($offlineMarks.Count -gt 0) { [math]::Round($offlineMarks[0].at, 1) } else { -1 }

    $retryGaps = @()
    for ($i = 1; $i -lt $offlineMarks.Count; $i++) {
        $retryGaps += [math]::Round($offlineMarks[$i].at - $offlineMarks[$i - 1].at, 1)
    }

    "徽标轨迹：$((@($mark) | ForEach-Object { "$([math]::Round($_.at,1))s:$($_.state)" }) -join ' -> ')"
    "首次落 offline = $firstOffline s（档位 0+2+5+10+15+30 = 62 s）"
    "落 offline 后的重试间隔（秒）：$($retryGaps -join ' / ')"

    $tail = if ($retryGaps.Count -ge 4) { $retryGaps[($retryGaps.Count - 4)..($retryGaps.Count - 1)] } else { @() }
    $tailOk = ($tail.Count -eq 4) -and (@($tail | Where-Object { $_ -ge 4.5 -and $_ -le 6.0 }).Count -eq 4)

    Test-E2eAssertion $session '重连档位走完才落 offline（≈62 s）' (
        $firstOffline -ge 55 -and $firstOffline -le 72) "首次 offline $firstOffline s"
    Test-E2eAssertion $session '档位耗尽后按约 5 秒一次继续重试（onclose 那条定时器）' $tailOk "末四次=$($tail -join ',')"

    $null = Save-CdpScreenshot $session (Join-Path $OutDir 'exhaust-5s-timer.png')

    $restarted = Start-Process -FilePath $BackendExe -WorkingDirectory $BackendWorkDir -PassThru `
        -Environment @{ ASPNETCORE_URLS = $Base; ASPNETCORE_ENVIRONMENT = 'Production' } `
        -RedirectStandardOutput (Join-Path $OutDir 'backend-cadence.log') `
        -RedirectStandardError (Join-Path $OutDir 'backend-cadence.err.log')
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 500
        try { Invoke-RestMethod "$Base/health" -TimeoutSec 2 | Out-Null; break } catch { }
    }
    "后端已起回 pid=$($restarted.Id)"

    Write-E2eSummary $session -OutDir $OutDir -Name "reconnect-cadence-$Port"
}
finally {
    Stop-E2eBrowser $session
}
