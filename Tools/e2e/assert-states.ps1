# 首页控制区的四态断言：Idle → Running → Paused → Resume → Stopping → Done。
#
# 为什么要这么验：这批判定（按钮矩阵、进度条形态、连接态）是纯前端逻辑，
# 单测只证明函数算得对，证明不了"页面真的把它接到 DOM 上了"。
#
# 前置：后端已在跑、且处于空闲态（脚本第一组断言就要求 Idle）。
# 用法：
#   .\assert-states.ps1 -Port 9333 -OutDir $env:TEMP\crawler-e2e\out -Skin comic
param(
    [int]$Port = 9333,
    [string]$Url = 'http://127.0.0.1:5180/',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [string]$Skin = 'cyan',
    [string]$ChromePath
)

. "$PSScriptRoot\cdp-lib.ps1"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$session = $null

try {
    $session = Start-E2eBrowser -Port $Port -ChromePath $ChromePath
    Open-E2ePage $session -Url $Url -WarmSeconds 9

    if ($Skin -ne 'cyan') {
        Invoke-CdpEval $session "document.documentElement.setAttribute('data-skin','$Skin'); document.dispatchEvent(new CustomEvent('cf:skinchange')); 'ok'" | Out-Null
        Start-Sleep -Seconds 1
    }

    $readJs = @'
(() => {
  const g = id => document.getElementById(id);
  const btn = id => { const b = g(id); return b ? { disabled: b.disabled, title: b.title } : null; };
  const fill = g('progressFill');
  return JSON.stringify({
    hasConsoleState: typeof ConsoleState,
    statusNameOf2: typeof ConsoleState === 'object' ? ConsoleState.statusName(2) : null,
    hasInlineMatrix: typeof controlAvailability !== 'undefined',
    link: g('linkState') ? g('linkState').dataset.state : null,
    status: g('statusText') ? g('statusText').textContent : null,
    buttons: { start: btn('btnStart'), pause: btn('btnPause'), resume: btn('btnResume'), stop: btn('btnStop') },
    progress: fill ? { state: fill.dataset.state, width: fill.style.width } : null,
    progressLabel: g('progressState') ? g('progressState').textContent : null,
    processed: g('processedCount') ? g('processedCount').textContent : null,
    queued: g('queuedCount') ? g('queuedCount').textContent : null
  });
})()
'@
    function Read-Dom { return (Invoke-CdpEval $session $readJs) | ConvertFrom-Json }
    function Ctl([string]$action) {
        return Invoke-CdpEval $session "(async () => { try { await connection.invoke('ControlCrawler','$action'); return 'ok'; } catch (e) { return 'err:' + (e && e.message ? e.message : e); } })()"
    }

    # ---- 0) 接线 ----
    $d0 = Read-Dom
    Test-E2eAssertion $session '页面加载了 ConsoleState' ($d0.hasConsoleState -eq 'object') "typeof=$($d0.hasConsoleState)"
    Test-E2eAssertion $session '数字枚举走 ConsoleState.statusName' ($d0.statusNameOf2 -eq 'Paused') "statusName(2)=$($d0.statusNameOf2)"
    Test-E2eAssertion $session '内联 controlAvailability 已移除' ($d0.hasInlineMatrix -eq $false) "typeof controlAvailability=$($d0.hasInlineMatrix)"
    Test-E2eAssertion $session '初始连接在线' ($d0.link -eq 'online') "link=$($d0.link)"

    # ---- 1) Idle ----
    Test-E2eAssertion $session 'Idle：只有开始抓取可点' (
        (-not $d0.buttons.start.disabled) -and $d0.buttons.pause.disabled -and
        $d0.buttons.resume.disabled -and $d0.buttons.stop.disabled) (
        "start=$(-not $d0.buttons.start.disabled) pause=$(-not $d0.buttons.pause.disabled) stop=$(-not $d0.buttons.stop.disabled)")
    Test-E2eAssertion $session 'Idle：停止按钮带原因' ($d0.buttons.stop.title.Length -gt 0) $d0.buttons.stop.title
    Save-CdpScreenshot $session (Join-Path $OutDir "state-$Skin-idle.png") | Out-Null

    # ---- 2) Running ----
    $startR = Ctl 'start'
    Test-E2eAssertion $session 'SignalR 启动返回 ok' ($startR -eq 'ok') $startR
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $dRun = $null
    while ($sw.Elapsed.TotalSeconds -lt 30) {
        Start-Sleep -Milliseconds 700
        $d = Read-Dom
        if ($d.status -eq '运行中') { $dRun = $d; break }
    }
    if (-not $dRun) { throw '没进到运行态（后端没在跑？种子为空？）' }
    Start-Sleep -Milliseconds 1500
    $dRun = Read-Dom
    Test-E2eAssertion $session 'Running：暂停与停止可点、开始禁用' (
        $dRun.buttons.start.disabled -and (-not $dRun.buttons.pause.disabled) -and (-not $dRun.buttons.stop.disabled)) (
        "start.disabled=$($dRun.buttons.start.disabled) pause.disabled=$($dRun.buttons.pause.disabled)")
    Test-E2eAssertion $session 'Running：开始按钮说明为什么不能点' ($dRun.buttons.start.title.Length -gt 0) $dRun.buttons.start.title
    Test-E2eAssertion $session 'Running：进度条 running 态且有宽度' (
        $dRun.progress.state -eq 'running' -and $dRun.progress.width -ne '0%') (
        "state=$($dRun.progress.state) width=$($dRun.progress.width) label=$($dRun.progressLabel)")
    Save-CdpScreenshot $session (Join-Path $OutDir "state-$Skin-running.png") | Out-Null

    # ---- 3) Paused ----
    $pauseR = Ctl 'pause'
    Test-E2eAssertion $session 'SignalR 暂停返回 ok' ($pauseR -eq 'ok') $pauseR
    $sw.Restart()
    $dPause = $null
    while ($sw.Elapsed.TotalSeconds -lt 20) {
        Start-Sleep -Milliseconds 700
        $d = Read-Dom
        if ($d.status -eq '已暂停') { $dPause = $d; break }
    }
    if (-not $dPause) {
        Test-E2eAssertion $session 'Paused：从服务端暂停' $false '20 秒内没进到已暂停'
    }
    else {
        Test-E2eAssertion $session 'Paused：继续与停止可点、暂停与开始禁用' (
            (-not $dPause.buttons.resume.disabled) -and (-not $dPause.buttons.stop.disabled) -and
            $dPause.buttons.start.disabled -and $dPause.buttons.pause.disabled) (
            "resume.disabled=$($dPause.buttons.resume.disabled) stop.disabled=$($dPause.buttons.stop.disabled)")
        Test-E2eAssertion $session 'Paused：进度条 paused 态 + 文案带已暂停' (
            $dPause.progress.state -eq 'paused' -and $dPause.progressLabel -like '已暂停在*') (
            "state=$($dPause.progress.state) label=$($dPause.progressLabel)")
        Test-E2eAssertion $session 'Paused：暂停按钮说明已经暂停' ($dPause.buttons.pause.title -like '*已经暂停*') $dPause.buttons.pause.title
        Save-CdpScreenshot $session (Join-Path $OutDir "state-$Skin-paused.png") | Out-Null
    }

    # ---- 4) Resume ----
    $resumeR = Ctl 'resume'
    Test-E2eAssertion $session 'SignalR 继续返回 ok' ($resumeR -eq 'ok') $resumeR
    $sw.Restart()
    $dRes = $null
    while ($sw.Elapsed.TotalSeconds -lt 20) {
        Start-Sleep -Milliseconds 700
        $d = Read-Dom
        if ($d.status -eq '运行中') { $dRes = $d; break }
    }
    Test-E2eAssertion $session 'Resume：回到运行态，暂停可点、继续禁用' (
        $dRes -and (-not $dRes.buttons.pause.disabled) -and $dRes.buttons.resume.disabled -and $dRes.progress.state -eq 'running') (
        $(if ($dRes) { "status=$($dRes.status) pause.disabled=$($dRes.buttons.pause.disabled) state=$($dRes.progress.state)" } else { '20 秒内没回到运行中' }))

    # ---- 5) Stopping：点真实按钮，抢捕那一刻 ----
    # Stopping 是 stopCrawler() 点下去时的乐观置位；服务端随后也会推 Stopping（活得太短，采样抢不到）。
    $hookJs = @'
(() => {
  window.__cfSeen = [];
  if (!window.__cfHook && typeof window.updateStatusDisplay === 'function') {
    const orig = window.updateStatusDisplay;
    window.updateStatusDisplay = function (s) {
      try { window.__cfSeen.push(ConsoleState.statusName(s && (s.currentStatus !== undefined ? s.currentStatus : s.status))); } catch (e) { }
      return orig.apply(this, arguments);
    };
    window.__cfHook = true;
  }
  return window.__cfHook ? 'hooked' : 'no-hook';
})()
'@
    $hookR = Invoke-CdpEval $session $hookJs
    Test-E2eAssertion $session '状态推送钩子装上' ($hookR -eq 'hooked') $hookR

    $snapJs = @'
(() => {
  const b = id => { const e = document.getElementById(id); return e ? (e.disabled ? 1 : 0) : -1; };
  return JSON.stringify([b('btnStart'), b('btnPause'), b('btnResume'), b('btnStop'),
    (document.getElementById('btnStop') || {}).title || '']);
})()
'@
    $stopWatch = [Diagnostics.Stopwatch]::StartNew()
    Invoke-CdpEval $session "document.getElementById('btnStop').click(); 'clicked'" | Out-Null
    $caught = $null
    for ($i = 0; $i -lt 40; $i++) {
        $snap = (Invoke-CdpEval $session $snapJs) | ConvertFrom-Json
        if ($snap[0] -eq 1 -and $snap[1] -eq 1 -and $snap[2] -eq 1 -and $snap[3] -eq 1) {
            $caught = @{ ms = $stopWatch.ElapsedMilliseconds; title = $snap[4] }
            break
        }
        Start-Sleep -Milliseconds 55
    }
    Test-E2eAssertion $session 'Stopping：点停止后四个按钮同时按住' ($null -ne $caught) (
        $(if ($caught) { "用了 $($caught.ms) ms" } else { '40 次采样 2.2 秒内没捕到全禁用' }))
    if ($caught) {
        Test-E2eAssertion $session 'Stopping：停止按钮说明在等它落地' ($caught.title -like '*正在停止*') $caught.title
        Save-CdpScreenshot $session (Join-Path $OutDir "state-$Skin-stopping.png") | Out-Null
    }
    "状态推送序列=$(Invoke-CdpEval $session 'JSON.stringify(window.__cfSeen || [])')"

    # ---- 6) Done ----
    $sw.Restart()
    $dDone = $null
    while ($sw.Elapsed.TotalSeconds -lt 60) {
        Start-Sleep -Milliseconds 800
        $d = Read-Dom
        if ($d.status -in @('空闲', '已停止', '已完成') -and $d.progress.state -eq 'done') { $dDone = $d; break }
    }
    if (-not $dDone) {
        Test-E2eAssertion $session 'Done：这一轮落地后是 done 态' $false '60 秒内没落地'
    }
    else {
        Test-E2eAssertion $session 'Done：只有开始抓取可点' (
            (-not $dDone.buttons.start.disabled) -and $dDone.buttons.pause.disabled -and
            $dDone.buttons.resume.disabled -and $dDone.buttons.stop.disabled) (
            "start.disabled=$($dDone.buttons.start.disabled) stop.disabled=$($dDone.buttons.stop.disabled)")
        Test-E2eAssertion $session 'Done：进度条满格但标成 done 且文案不带数字' (
            $dDone.progress.state -eq 'done' -and $dDone.progress.width -eq '100%' -and $dDone.progressLabel -eq '本轮已结束') (
            "state=$($dDone.progress.state) width=$($dDone.progress.width) label=$($dDone.progressLabel)")
        Save-CdpScreenshot $session (Join-Path $OutDir "state-$Skin-done.png") | Out-Null
    }

    Write-E2eSummary $session -OutDir $OutDir -Name "$Skin-$Port"
}
finally {
    Stop-E2eBrowser $session
}
