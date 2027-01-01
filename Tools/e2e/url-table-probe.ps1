# 「已抓取网址」表的同行合并断言。
#
# 背景：同一页面会推多次 CrawlCompleted，先到的那条只有 url（表里就是「未知 / N/A」），
# 后到的才带 content-type / content-length。原实现每来一条插一行，同一 URL 在表里占两行。
#
# 这个夹具必须"开着页面真跑一轮"才能验：表格数据只来自实时推送，刷新页面就空了。
#
# 用法：
#   .\url-table-probe.ps1 -Port 9336 -RunSeconds 30
param(
    [int]$Port = 9336,
    [string]$Url = 'http://127.0.0.1:5180/',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [int]$RunSeconds = 30,
    [string]$ChromePath
)

. "$PSScriptRoot\cdp-lib.ps1"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$session = $null

try {
    $session = Start-E2eBrowser -Port $Port -ChromePath $ChromePath
    Open-E2ePage $session -Url $Url -WarmSeconds 9

    Invoke-CdpEval $session "(async () => { await connection.invoke('ControlCrawler','start'); return 'ok'; })()" | Out-Null
    "抓 $RunSeconds 秒…"
    Start-Sleep -Seconds $RunSeconds
    Invoke-CdpEval $session "(async () => { try { await connection.invoke('ControlCrawler','stop'); } catch (e) { } return 'ok'; })()" | Out-Null

    # 等这一轮落地，再读表
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 45) {
        Start-Sleep -Milliseconds 700
        $st = Invoke-CdpEval $session "document.getElementById('statusText').textContent"
        if ($st -in @('空闲', '已停止', '已完成')) { break }
    }

    $tableJs = @'
(() => {
  const rows = Array.from(document.querySelectorAll('#urlList tr')).filter(r => r.id !== 'urlListEmpty');
  const items = rows.map(r => ({
    url: r.dataset.url || (r.children[0] ? r.children[0].textContent : ''),
    cells: Array.from(r.children).map(c => c.textContent.trim()),
    hasDataset: !!r.dataset.row
  }));
  const seen = {};
  let dup = 0;
  for (const it of items) {
    if (!it.url) continue;
    seen[it.url] = (seen[it.url] || 0) + 1;
    if (seen[it.url] === 2) dup++;
  }
  // 空壳行：有 URL，但类型是"未知"且大小是"N/A"
  const shells = items.filter(it => it.cells[2] === '未知' && it.cells[3] === 'N/A').length;
  return JSON.stringify({
    rowCount: items.length,
    duplicateUrls: dup,
    shellRows: shells,
    items: items.slice(0, 12)
  });
})()
'@
    $t = (Invoke-CdpEval $session $tableJs) | ConvertFrom-Json
    $shot = Save-CdpScreenshot $session (Join-Path $OutDir 'url-table.png')

    "--- 已抓取网址表 ---"
    "行数 = $($t.rowCount)  重复 URL = $($t.duplicateUrls)  空壳行（未知/N/A）= $($t.shellRows)"
    foreach ($it in $t.items) {
        "  [$($it.url)]  $($it.cells -join ' | ')"
    }
    "截图：$shot"

    Test-E2eAssertion $session '表里有数据（真的抓到了）' ($t.rowCount -gt 0) "rows=$($t.rowCount)"
    Test-E2eAssertion $session '同一 URL 不再占两行' ($t.duplicateUrls -eq 0) "重复=$($t.duplicateUrls)"
    Test-E2eAssertion $session '没有「未知 / N/A」空壳行' ($t.shellRows -eq 0) "空壳=$($t.shellRows)"

    Write-E2eSummary $session -OutDir $OutDir -Name "url-table-$Port"
}
finally {
    Stop-E2eBrowser $session
}
