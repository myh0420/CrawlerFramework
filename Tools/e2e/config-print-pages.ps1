<#
.SYNOPSIS
    Config 页 8 个页签逐个出真 PDF，断言每个都只占 1 页。
.DESCRIPTION
    第 145 项的现场：print 段里「.panel { break-inside: avoid }」把 Config 的页签容器
    （就 是 .tab-content.panel）当成了不可分割的单元，「字段抽取」那一页加上页头和页签一共
    980px，而当时的默认纸是 Letter（Chromium/Edge 的默认，可用高约 965px）—— 整块被推到第 2 页，
    第 1 页只剩标题和页签，白扔一张纸。屏幕上完全看不出来，只有真 PDF 才现形。

    第 146 项起 @page 固定 size: A4（可用高约 1032px），同一份内容余量从「差 15px」变成
    「多出 69px」。这也意味着：如果以后有人把 @page 的 size 删掉，纸张会退回 Letter，
    这个脚本的断言会立刻变红 —— 它同时锁着「纸张是 A4」和「每个页签只占 1 页」两件事。

    这个脚本就是当时的取证过程，入仓是为了下次能复跑：8 个页签各点一次、各出一份 PDF、
    数页数。数页用的是 PDF 里的 /Type /Page 对象数，不依赖任何第三方库。

    跑法：
        .\config-print-pages.ps1 -Port 9355 -BackendPid <CrawlerMonitor 的 pid>
    前置：后端在 http://127.0.0.1:5180 跑着，本机有 Edge。
#>
param(
    [int]$Port = 9355,
    [string]$Base = 'http://127.0.0.1:5180',
    [string]$OutDir,
    [int]$BackendPid
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'cdp-lib.ps1')

if (-not $OutDir) { $OutDir = Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Get-PdfPageCount {
    param([string]$Path)
    $s = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($Path))
    return ([regex]::Matches($s, '/Type\s*/Page(?![s])')).Count
}

$tabs = @('basic', 'domains', 'performance', 'antibot', 'proxy', 'storage', 'seeds', 'parsing')

$session = Start-E2eBrowser -Port $Port -Width 1440 -Height 900
try {
    Open-E2ePage $session "$Base/Config" -WarmSeconds 5

    foreach ($t in $tabs) {
        Invoke-CdpEval $session "document.getElementById('$t-tab').click(); 'ok'" | Out-Null
        # bootstrap 的 fade 要等 transitionend 才补 show；无头渲染不推进过渡，等 900ms 会拿到中间态
        Start-Sleep -Milliseconds 2600

        $shown = Invoke-CdpEval $session @"
(function(){
  var p = document.getElementById('$t');
  if (!p) return 'no-pane';
  return p.classList.contains('show') && getComputedStyle(p).opacity === '1' ? 'shown' : 'hidden';
})()
"@

        $resp = Send-Cdp $session 'Page.printToPDF' @{
            printBackground     = $true
            preferCSSPageSize   = $true
            displayHeaderFooter = $false
        }
        $pdf = Join-Path $OutDir "config-$t.pdf"
        [IO.File]::WriteAllBytes($pdf, [Convert]::FromBase64String($resp.result.data))
        $pages = Get-PdfPageCount $pdf

        Test-E2eAssertion $session "页签 $t 打印后可见" ($shown -eq 'shown') "state=$shown"
        Test-E2eAssertion $session "页签 $t 打印只占 1 页" ($pages -eq 1) "pages=$pages bytes=$((Get-Item -LiteralPath $pdf).Length)"
    }
}
finally {
    Stop-E2eBrowser -Session $session
    Write-E2eSummary $session -OutDir $OutDir -Name 'config-print'
}
