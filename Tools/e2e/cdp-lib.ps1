# 仓库自带的 UI 断言脚本的公共部分：起无头浏览器、连 CDP、求值、截图、计数。
# 只依赖本机 Chrome/Chromium/Edge 的可执行文件，不绑定具体用户目录。
#
# 用法（由调用方 dot-source）：
#   . "$PSScriptRoot\cdp-lib.ps1"
#   $s = Start-E2eBrowser -Port 9333 -Width 1280 -Height 960
#   Open-E2ePage $s -Url 'http://127.0.0.1:5180/'
#   Invoke-CdpEval $s "document.title"

$ErrorActionPreference = 'Stop'

function Resolve-E2eChrome {
    <#
    .SYNOPSIS
    找可用的 Chromium 内核浏览器：参数 > 环境变量 > 常见安装位置。
    #>
    param([string]$ChromePath, [string]$PreferPath)

    if ($ChromePath -and (Test-Path -LiteralPath $ChromePath)) { return $ChromePath }
    if ($env:CRAWLER_E2E_CHROME -and (Test-Path -LiteralPath $env:CRAWLER_E2E_CHROME)) { return $env:CRAWLER_E2E_CHROME }
    if ($PreferPath -and (Test-Path -LiteralPath $PreferPath)) { return $PreferPath }

    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'ms-playwright'),
        'C:\Program Files\Google\Chrome\Application\chrome.exe',
        'C:\Program Files (x86)\Google\Chrome\Application\chrome.exe',
        'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe',
        'C:\Program Files\Microsoft\Edge\Application\msedge.exe'
    )

    foreach ($c in $candidates) {
        if (-not $c) { continue }
        if ($c -like '*.exe' -and (Test-Path -LiteralPath $c)) { return $c }
        if (Test-Path -LiteralPath $c) {
            $found = Get-ChildItem -LiteralPath $c -Recurse -Filter 'chrome.exe' -ErrorAction SilentlyContinue |
                Select-Object -First 1 -ExpandProperty FullName
            if ($found) { return $found }
            $found = Get-ChildItem -LiteralPath $c -Recurse -Filter 'msedge.exe' -ErrorAction SilentlyContinue |
                Select-Object -First 1 -ExpandProperty FullName
            if ($found) { return $found }
        }
    }

    throw '找不到 Chromium 内核浏览器：用 -ChromePath 指定，或设环境变量 CRAWLER_E2E_CHROME，或装 Playwright 的 chromium。'
}

function Start-E2eBrowser {
    <#
    .SYNOPSIS
    起一个无头浏览器并返回会话对象（进程 + WebSocket 客户端）。
    #>
    param(
        [int]$Port,
        [int]$Width = 1280,
        [int]$Height = 960,
        [string]$ProfileRoot,
        [string]$ChromePath
    )

    if (-not $ProfileRoot) { $ProfileRoot = Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e' }
    New-Item -ItemType Directory -Force -Path $ProfileRoot | Out-Null
    $profileDir = Join-Path $ProfileRoot "cdp-$Port"
    if (Test-Path -LiteralPath $profileDir) { cmd /c "rd /s /q `"$profileDir`"" | Out-Null }

    $chrome = Resolve-E2eChrome -ChromePath $ChromePath
    $proc = Start-Process -FilePath $chrome -PassThru -WindowStyle Hidden -ArgumentList @(
        '--headless=new', '--no-sandbox', '--disable-gpu', '--disable-sync',
        "--window-size=$Width,$Height",
        "--user-data-dir=$profileDir",
        "--remote-debugging-port=$Port",
        'about:blank'
    )

    $deadline = (Get-Date).AddSeconds(30)
    $targets = $null
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 400
        $raw = & curl.exe -s "http://127.0.0.1:$Port/json/list" 2>$null
        if ($raw) {
            $targets = ($raw -join "`n") | ConvertFrom-Json
            if ($targets) { break }
        }
    }
    if (-not $targets) {
        try { $proc | Stop-Process -Force -ErrorAction SilentlyContinue } catch { }
        throw "CDP 没起来（端口 $Port）"
    }

    $page = $targets | Where-Object { $_.type -eq 'page' } | Select-Object -First 1
    Add-Type -AssemblyName System.Net.WebSockets
    $client = [System.Net.WebSockets.ClientWebSocket]::new()
    $client.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait()

    return [pscustomobject]@{
        Port     = $Port
        Process  = $proc
        Client   = $client
        Chrome   = $chrome
        MsgId    = 0
        Pass     = 0
        Fail     = 0
        Results  = [System.Collections.Generic.List[string]]::new()
    }
}

function Connect-CdpSession {
    <#
    .SYNOPSIS
    连到一个已经在跑的 Chromium 内核（桌面壳的 WebView2、或别人起的无头浏览器），不自己启动。
    桌面壳的用法：先设 WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9222 再起壳。
    #>
    param([int]$Port = 9222, [int]$TimeoutSeconds = 25, [string]$UrlLike)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $targets = $null
    while ((Get-Date) -lt $deadline) {
        $raw = & curl.exe -s --max-time 5 "http://127.0.0.1:$Port/json/list" 2>$null
        if ($raw) {
            $targets = ($raw -join "`n") | ConvertFrom-Json
            if ($targets) { break }
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $targets) { throw "连不上 CDP 端口 $Port（WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS 没传到子进程？）" }

    $pages = $targets | Where-Object { $_.type -eq 'page' }
    if ($UrlLike) { $pages = $pages | Where-Object { $_.url -like $UrlLike } }
    $page = $pages | Select-Object -First 1
    if (-not $page) { throw "CDP 端口 $Port 上没有匹配的页面目标（有 $($targets.Count) 个 target）" }

    Add-Type -AssemblyName System.Net.WebSockets
    $client = [System.Net.WebSockets.ClientWebSocket]::new()
    $client.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait()

    return [pscustomobject]@{
        Port    = $Port
        Process = $null
        Client  = $client
        Chrome  = '(已有实例)'
        MsgId   = 0
        Pass    = 0
        Fail    = 0
        Results = [System.Collections.Generic.List[string]]::new()
        PageUrl = $page.url
        Title   = $page.title
    }
}

function Stop-E2eBrowser {
    param($Session)

    if (-not $Session) { return }
    try {
        $Session.Client.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, 'bye', [Threading.CancellationToken]::None).Wait(2000) | Out-Null
    }
    catch { }
    try { $Session.Process | Stop-Process -Force -ErrorAction SilentlyContinue } catch { }
}
function Send-Cdp {
    param($Session, [string]$Method, $Params)

    $Session.MsgId++
    $payload = @{ id = $Session.MsgId; method = $Method; params = $Params } | ConvertTo-Json -Depth 10 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($payload)
    $Session.Client.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, [Threading.CancellationToken]::None).Wait()

    while ($true) {
        $buf = New-Object byte[] 262144
        $seg = [ArraySegment[byte]]::new($buf)
        $sb = [Text.StringBuilder]::new()
        do {
            $res = $Session.Client.ReceiveAsync($seg, [Threading.CancellationToken]::None).Result
            $sb.Append([Text.Encoding]::UTF8.GetString($buf, 0, $res.Count)) | Out-Null
        } while (-not $res.EndOfMessage)

        $obj = $sb.ToString() | ConvertFrom-Json
        if ($obj.id -eq $Session.MsgId) { return $obj }
    }
}

function Invoke-CdpEval {
    param($Session, [string]$Expression)

    $r = Send-Cdp $Session 'Runtime.evaluate' @{ expression = $Expression; returnByValue = $true; awaitPromise = $true }
    return $r.result.result.value
}

function Open-E2ePage {
    param($Session, [string]$Url, [int]$WarmSeconds = 9)

    Send-Cdp $Session 'Page.enable' @{} | Out-Null
    Send-Cdp $Session 'Runtime.enable' @{} | Out-Null
    Send-Cdp $Session 'Page.navigate' @{ url = $Url } | Out-Null
    Start-Sleep -Seconds $WarmSeconds
}

function Save-CdpScreenshot {
    param($Session, [string]$Path, $Clip)

    $p = @{ format = 'png'; captureBeyondViewport = $true }
    if ($Clip) {
        $p.remove('captureBeyondViewport')
        $p['clip'] = $Clip
    }

    $resp = Send-Cdp $Session 'Page.captureScreenshot' $p
    $dir = Split-Path -Parent $Path
    if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    [IO.File]::WriteAllBytes($Path, [Convert]::FromBase64String($resp.result.data))
    return $Path
}

function Test-E2eAssertion {
    <#
    .SYNOPSIS
    记一条断言：控制台打 [PASS]/[FAIL]，同时累到会话计数器里。
    #>
    param($Session, [string]$Name, [bool]$Ok, [string]$Detail)

    if ($Ok) { $Session.Pass++ } else { $Session.Fail++ }
    $flag = if ($Ok) { 'PASS' } else { 'FAIL' }
    $line = "[$flag] $Name" + $(if ($Detail) { " | $Detail" } else { '' })
    $Session.Results.Add($line)
    $line
}

function Write-E2eSummary {
    param($Session, [string]$OutDir, [string]$Name = 'e2e')

    "--- 汇总 ---"
    "PASS=$($Session.Pass) FAIL=$($Session.Fail)"
    if ($OutDir) {
        New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
        $Session.Results | Set-Content -LiteralPath (Join-Path $OutDir "assert-$Name.txt") -Encoding utf8
    }
    if ($Session.Fail -gt 0) { throw "UI 断言失败 $($Session.Fail) 条" }
}
