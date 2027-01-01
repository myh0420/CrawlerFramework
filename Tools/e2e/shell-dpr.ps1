# 桌面壳（WebView2）内的 devicePixelRatio（第 143 项补的验收口径）。
#
# 背景：本机系统 DPI 只有 96（100% 缩放），真「Windows 系统缩放 150% / 200%」在这台机器上验不了。
# 能验的是「壳内 CSS 层在更高 DPR 下的布局与绘制」：用 CDP 的 Emulation.setDeviceMetricsOverride
# 把 deviceScaleFactor 顶到 1.5 / 2，看 devicePixelRatio、有没有横向溢出、截图实际落多少像素。
# 不能验的是「系统缩放 200% 时 WebView2 自己的栅格化质量」，这一点不要拿本脚本的结论去覆盖。
#
# 用法：
#   $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=9222'
#   Start-Process <ShellExe> -WorkingDirectory <ShellDir>
#   .\shell-dpr.ps1 -CdpPort 9222
param(
    [int]$CdpPort = 9222,
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [string]$ShellExe,
    [string]$ShellWorkDir,
    [int]$Width = 1440,
    [int]$Height = 900
)

. "$PSScriptRoot\cdp-lib.ps1"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

if ($ShellExe) {
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=$CdpPort"
    Start-Process -FilePath $ShellExe -WorkingDirectory $ShellWorkDir | Out-Null
    Start-Sleep -Seconds 12
}

$session = Connect-CdpSession -Port $CdpPort -TimeoutSeconds 40 -UrlLike "$Base*"
"连上：$($session.Title)"

function Measure-Shell([double]$Dsf) {
    Send-Cdp $session 'Emulation.setDeviceMetricsOverride' @{
        width = $Width; height = $Height; deviceScaleFactor = $Dsf; mobile = $false
    } | Out-Null
    Start-Sleep -Milliseconds 900

    $m = Invoke-CdpEval $session 'JSON.stringify({ dpr: window.devicePixelRatio, iw: window.innerWidth, sw: document.documentElement.scrollWidth, overflowX: document.documentElement.scrollWidth > window.innerWidth })' | ConvertFrom-Json
    # 路径自己算，不依赖 Save-CdpScreenshot 的返回值（那边只写文件、不保证把路径交回来）
    $shot = Join-Path $OutDir ("shell-dpr{0}.png" -f $Dsf)
    $null = Save-CdpScreenshot $session $shot

    Add-Type -AssemblyName System.Drawing
    $img = [System.Drawing.Image]::FromFile($shot)
    $w = $img.Width; $ph = $img.Height
    $img.Dispose()

    [pscustomobject]@{
        Dsf = $Dsf; Dpr = $m.dpr; InnerW = $m.iw; ScrollW = $m.sw
        Overflow = $m.overflowX; PngW = $w; PngH = $ph; Shot = $shot
    }
}

try {
    $m1 = Measure-Shell 1   # 注意：别叫 $base —— 参数 $Base 是 [string]，同名会被强转成字符串
    $q15 = Measure-Shell 1.5
    $q2 = Measure-Shell 2

    Send-Cdp $session 'Emulation.clearDeviceMetricsOverride' @{} | Out-Null
    Start-Sleep -Milliseconds 600
    $back = Invoke-CdpEval $session 'JSON.stringify({ dpr: window.devicePixelRatio, iw: window.innerWidth })' | ConvertFrom-Json

    '--- 壳内 DPR 取证 ---'
    foreach ($r in @($m1, $q15, $q2)) {
        "dsf={0,-3} devicePixelRatio={1,-4} innerWidth={2,-5} scrollWidth={3,-5} 横向溢出={4,-6} 截图={5}x{6}  {7}" -f `
            $r.Dsf, $r.Dpr, $r.InnerW, $r.ScrollW, $r.Overflow, $r.PngW, $r.PngH, (Split-Path -Leaf $r.Shot)
    }
    "clear 之后恢复：devicePixelRatio=$($back.dpr) innerWidth=$($back.iw)"

    Test-E2eAssertion $session '壳内 dsf=1 截图宽 ≈ innerWidth×dpr（滚动条占位允许 ±20）' (
        [math]::Abs($m1.PngW - [math]::Round($m1.InnerW * $m1.Dpr)) -le 20) "png=$($m1.PngW)"
    Test-E2eAssertion $session '壳内 dsf=1.5 时 devicePixelRatio 跟着变 1.5' ($q15.Dpr -eq 1.5) "dpr=$($q15.Dpr)"
    Test-E2eAssertion $session '壳内 dsf=1.5 截图实际落 ≈2160 像素宽（不是只改了个数）' (
        [math]::Abs($q15.PngW - 2160) -le 20) "png=$($q15.PngW)x$($q15.PngH)"
    Test-E2eAssertion $session '壳内 dsf=2 截图实际落 ≈2880 像素宽' (
        $q2.PngW -ge 2860 -and $q2.PngW -le 2900) "png=$($q2.PngW)x$($q2.PngH)"
    Test-E2eAssertion $session '壳内高 DPR 下没有横向溢出' (
        (-not $q15.Overflow) -and (-not $q2.Overflow)) "1.5:sw=$($q15.ScrollW) 2:sw=$($q2.ScrollW)"
    Test-E2eAssertion $session '清掉模拟后壳恢复本机 dpr' ($back.dpr -eq 1) "dpr=$($back.dpr) iw=$($back.iw)"

    Write-E2eSummary $session -OutDir $OutDir -Name 'shell-dpr'
}
finally {
    try { $session.Client.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, 'bye', [Threading.CancellationToken]::None).Wait(2000) | Out-Null } catch { }
}
