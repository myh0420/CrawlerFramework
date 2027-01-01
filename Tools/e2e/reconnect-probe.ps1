# 连接生命周期断言：断线时界面要说出来，重连后按钮要按真实状态恢复。
#
# 三种"断"法，代价不同，验的东西也不同：
#   -Mode kill    杀进程。TCP 立刻 RST，传输层当场感知 → 预期 ~1 秒内切"重连中"
#   -Mode silent  挂起进程（线程 Suspend，socket 不断、只是不响应），等价于拔网线/路由黑洞
#                 → 只能等 SignalR 的 server timeout（默认 30 秒）
#   -Mode exhaust 断开后一直不重启，等自动重连档位 [0,2,5,10,15,30] 全部耗尽 → onclose → 5 秒后再连
#
# 前置：后端已在跑。脚本会自己杀/挂起/重启它，跑完把后端留在运行状态。
# 用法：
#   .\reconnect-probe.ps1 -Mode kill -Port 9334 -BackendExe <exe> -BackendWorkDir <dir>
param(
    [ValidateSet('kill', 'silent', 'exhaust')]
    [string]$Mode = 'kill',
    [int]$Port = 9334,
    [string]$Url = 'http://127.0.0.1:5180/',
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [string]$BackendExe,
    [string]$BackendWorkDir,
    [string]$ChromePath,
    [int]$DetectWaitSeconds = 70,
    [int]$ReconnectWaitSeconds = 110
)

. "$PSScriptRoot\cdp-lib.ps1"

if (-not $BackendExe) { throw '需要 -BackendExe（后端可执行文件路径），脚本要靠它重启服务' }
if (-not $BackendWorkDir) { $BackendWorkDir = Split-Path -Parent $BackendExe }

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# 挂起/恢复进程：静默断场景用。
# 只 Suspend 不 Resume 会把后端留在假死状态，所以 finally 里必须兜一次 Resume。
if (-not ('Win32.NativeMethods' -as [type])) {
    Add-Type -Namespace Win32 -Name NativeMethods -MemberDefinition @'
[DllImport("ntdll.dll", SetLastError = true)] public static extern int NtSuspendProcess(IntPtr processHandle);
[DllImport("ntdll.dll", SetLastError = true)] public static extern int NtResumeProcess(IntPtr processHandle);
'@
}

function Start-Backend {
    $p = Start-Process -FilePath $BackendExe -WorkingDirectory $BackendWorkDir -PassThru `
        -Environment @{ ASPNETCORE_URLS = $Base; ASPNETCORE_ENVIRONMENT = 'Production' } `
        -RedirectStandardOutput (Join-Path $OutDir 'backend-e2e.log') `
        -RedirectStandardError (Join-Path $OutDir 'backend-e2e.err.log')
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 60) {
        try {
            $r = Invoke-WebRequest "$Base/health" -TimeoutSec 2
            if ($r.StatusCode -eq 200) { break }
        }
        catch { Start-Sleep -Milliseconds 300 }
    }
    return $p.Id
}

$session = $null
$suspended = $null

try {
    $session = Start-E2eBrowser -Port $Port -ChromePath $ChromePath
    Open-E2ePage $session -Url $Url -WarmSeconds 9

    $readJs = @'
(() => {
  const g = id => document.getElementById(id);
  const b = id => { const e = g(id); return e ? { disabled: e.disabled, title: e.title } : null; };
  const link = g('linkState');
  return JSON.stringify({
    link: link ? link.dataset.state : null,
    linkText: link ? link.textContent : null,
    hubState: (typeof connection !== 'undefined' && connection) ? connection.state : null,
    status: g('statusText') ? g('statusText').textContent : null,
    buttons: { start: b('btnStart'), pause: b('btnPause'), resume: b('btnResume'), stop: b('btnStop') }
  });
})()
'@
    function Read-Dom { return (Invoke-CdpEval $session $readJs) | ConvertFrom-Json }

    $d1 = Read-Dom
    Test-E2eAssertion $session '初始：连接在线' ($d1.link -eq 'online' -and $d1.linkText -eq '已连接') "link=$($d1.link) hub=$($d1.hubState)"

    # 进运行态，让"断开"有代价可看
    Invoke-CdpEval $session "(async () => { await connection.invoke('ControlCrawler','start'); return 'ok'; })()" | Out-Null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 30) {
        Start-Sleep -Milliseconds 600
        $d = Read-Dom
        if ($d.status -eq '运行中') { break }
    }
    Test-E2eAssertion $session '断开前：在运行态，暂停/停止可点' ((-not $d.buttons.pause.disabled) -and (-not $d.buttons.stop.disabled)) "status=$($d.status)"
    Save-CdpScreenshot $session (Join-Path $OutDir "reconnect-$Mode-1-online.png") | Out-Null

    # ---- 制造断开 ----
    $bp = Get-Process -Name (Split-Path -LeafBase $BackendExe) -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $bp) { throw "找不到后端进程（$BackendExe）" }

    switch ($Mode) {
        'kill' {
            "杀后端 pid=$($bp.Id)"
            Stop-Process -Id $bp.Id -Force
        }
        'silent' {
            "挂起后端 pid=$($bp.Id)（socket 不断，只是不响应）"
            [Win32.NativeMethods]::NtSuspendProcess($bp.Handle) | Out-Null
            $suspended = $bp
        }
        'exhaust' {
            "杀掉后端且暂时不重启，等重连档位耗尽 pid=$($bp.Id)"
            Stop-Process -Id $bp.Id -Force
        }
    }

    $breakAt = Get-Date
    $dDown = $null
    $sw.Restart()
    while ($sw.Elapsed.TotalSeconds -lt $DetectWaitSeconds) {
        Start-Sleep -Milliseconds 700
        $d = Read-Dom
        if ($d.link -ne 'online') { $dDown = $d; break }
    }
    $detectSec = [Math]::Round(((Get-Date) - $breakAt).TotalSeconds, 1)

    Test-E2eAssertion $session "断开（$Mode）：界面自己说出来" ($null -ne $dDown) (
        $(if ($dDown) { "link=$($dDown.link) text=$($dDown.linkText) 用了 $detectSec s" } else { "$DetectWaitSeconds 秒内徽标仍是 online" }))

    if ($dDown) {
        Test-E2eAssertion $session '断开：四个按钮全部按住' (
            $dDown.buttons.start.disabled -and $dDown.buttons.pause.disabled -and
            $dDown.buttons.resume.disabled -and $dDown.buttons.stop.disabled) (
            "start=$($dDown.buttons.start.disabled) pause=$($dDown.buttons.pause.disabled) resume=$($dDown.buttons.resume.disabled) stop=$($dDown.buttons.stop.disabled)")
        Test-E2eAssertion $session '断开：按钮原因说的是连接' ($dDown.buttons.start.title -like '*重连*' -or $dDown.buttons.start.title -like '*断开*') $dDown.buttons.start.title
        Test-E2eAssertion $session '断开：主状态字标了连接已断' ($dDown.status -like '*连接已断*') "status=$($dDown.status)"
        Save-CdpScreenshot $session (Join-Path $OutDir "reconnect-$Mode-2-down.png") | Out-Null
    }

    if ($Mode -eq 'exhaust') {
        # 档位 0+2+5+10+15+30 = 62 秒耗尽，再过 5 秒 onclose 里重试一次
        "等重连档位耗尽（约 70 秒）…"
        Start-Sleep -Seconds 72
        $dEx = Read-Dom
        Test-E2eAssertion $session '档位耗尽：徽标落到 offline 或仍在 reconnecting（服务端一直没起）' (
            $dEx.link -in @('offline', 'reconnecting')) "link=$($dEx.link) text=$($dEx.linkText) hub=$($dEx.hubState)"
        Test-E2eAssertion $session '档位耗尽：四个按钮仍按住' (
            $dEx.buttons.start.disabled -and $dEx.buttons.stop.disabled) "start.disabled=$($dEx.buttons.start.disabled)"
        Save-CdpScreenshot $session (Join-Path $OutDir "reconnect-$Mode-3-exhausted.png") | Out-Null
    }

    # ---- 恢复 ----
    if ($suspended) {
        "恢复后端 pid=$($suspended.Id)"
        [Win32.NativeMethods]::NtResumeProcess($suspended.Handle) | Out-Null
        $suspended = $null
        $restartAt = Get-Date
    }
    else {
        $null = Start-Backend
        $restartAt = Get-Date
    }

    $dUp = $null
    $sw.Restart()
    while ($sw.Elapsed.TotalSeconds -lt $ReconnectWaitSeconds) {
        Start-Sleep -Milliseconds 700
        $d = Read-Dom
        if ($d.link -eq 'online' -and $d.hubState -eq 'Connected') { $dUp = $d; break }
    }
    $reconnectSec = [Math]::Round(((Get-Date) - $restartAt).TotalSeconds, 1)

    Test-E2eAssertion $session '恢复：页面自己连回来了' ($null -ne $dUp) (
        $(if ($dUp) { "link=$($dUp.link) hub=$($dUp.hubState) 距恢复 $reconnectSec s" } else { "$ReconnectWaitSeconds 秒内没回到 online" }))
    if ($dUp) {
        # 注意：silent 模式恢复后那一轮还在跑（只是线程被挂起过），所以恢复后不一定是 Idle ——
        # 断言只能要求"按钮与状态字一致"，不能写死成"开始可点"。
        $busy = $dUp.status -like '*运行中*' -or $dUp.status -like '*已暂停*'
        Test-E2eAssertion $session '恢复后：按钮与状态字一致（不再一律全灰）' (
            $dUp.buttons.start.disabled -eq $busy -and $dUp.buttons.stop.disabled -eq (-not $busy)) (
            "status=$($dUp.status) start.disabled=$($dUp.buttons.start.disabled) stop.disabled=$($dUp.buttons.stop.disabled)")
        Test-E2eAssertion $session '恢复后：状态字不再带连接后缀' ($dUp.status -notlike '*连接已断*') "status=$($dUp.status)"
        Save-CdpScreenshot $session (Join-Path $OutDir "reconnect-$Mode-4-back.png") | Out-Null
    }

    Write-E2eSummary $session -OutDir $OutDir -Name "reconnect-$Mode-$Port"
}
finally {
    if ($suspended) {
        try {
            [Win32.NativeMethods]::NtResumeProcess($suspended.Handle) | Out-Null
        }
        catch { }
    }
    Stop-E2eBrowser $session
}
