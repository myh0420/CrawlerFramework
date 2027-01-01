# 高分屏 / 窄屏布局断言。
#
# 为什么不在命令行上试：chromium 的 --force-device-scale-factor 在本机静默失败（进程起来但还是 dpr 1），
# 用它"验高分屏"只会得到假通过。CDP 的 Emulation.setDeviceMetricsOverride 能真改 devicePixelRatio，
# 所以 dpr 只在 CDP 下验。
#
# 用法：
#   .\viewport-probe.ps1 -Width 1440 -Height 900 -Scale 1.5 -Skin comic -Port 9335
param(
    [int]$Port = 9335,
    [string]$Url = 'http://127.0.0.1:5180/',
    [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'crawler-e2e\out'),
    [string]$Skin = 'cyan',
    [int]$Width = 1440,
    [int]$Height = 900,
    [double]$Scale = 1.0,
    [string]$ChromePath
)

. "$PSScriptRoot\cdp-lib.ps1"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$session = $null

try {
    $session = Start-E2eBrowser -Port $Port -Width ([int]($Width * $Scale)) -Height ([int]($Height * $Scale)) -ChromePath $ChromePath
    Open-E2ePage $session -Url $Url -WarmSeconds 9

    if ($Skin -ne 'cyan') {
        Invoke-CdpEval $session "document.documentElement.setAttribute('data-skin','$Skin'); document.dispatchEvent(new CustomEvent('cf:skinchange')); 'ok'" | Out-Null
        Start-Sleep -Seconds 1
    }

    Send-Cdp $session 'Emulation.setDeviceMetricsOverride' @{
        width             = $Width
        height            = $Height
        deviceScaleFactor = $Scale
        mobile            = $false
    } | Out-Null
    Start-Sleep -Seconds 2

    $probeJs = @'
(() => {
  const doc = document.documentElement;
  const ids = ['btnStart','btnPause','btnResume','btnStop','linkState','progressFill','progressState'];
  const boxes = ids.map(id => {
    const e = document.getElementById(id);
    if (!e) return { id: id, missing: true };
    const r = e.getBoundingClientRect();
    return { id: id, x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.width), h: Math.round(r.height),
             out: r.right > window.innerWidth + 1 || r.left < -1 || r.bottom > window.innerHeight + 1 };
  });
  // 控制区四个按钮两两不重叠（窄屏下容易挤到换行却叠一起）
  let btnOverlap = 0;
  const btnBoxes = boxes.filter(b => b.id.startsWith('btn') && !b.missing);
  for (let i = 0; i < btnBoxes.length; i++) {
    for (let j = i + 1; j < btnBoxes.length; j++) {
      const a = btnBoxes[i], b = btnBoxes[j];
      const ix = Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x);
      const iy = Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y);
      if (ix > 2 && iy > 2) btnOverlap++;
    }
  }
  const cards = Array.from(document.querySelectorAll('.card')).slice(0, 6).map(c => {
    const r = c.getBoundingClientRect();
    return { x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.width), h: Math.round(r.height) };
  });
  let cardOverlap = 0;
  for (let i = 0; i < cards.length; i++) {
    for (let j = i + 1; j < cards.length; j++) {
      const a = cards[i], b = cards[j];
      if (!(a.w && b.w)) continue;
      const ix = Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x);
      const iy = Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y);
      if (ix > 2 && iy > 2) cardOverlap++;
    }
  }
  // 正文最小字号：高分屏下若还用 px 写死的小字，放大后会明显偏小
  const body = getComputedStyle(document.body);
  return JSON.stringify({
    dpr: window.devicePixelRatio,
    viewport: [window.innerWidth, window.innerHeight],
    scrollWidth: doc.scrollWidth,
    horizontalScroll: doc.scrollWidth > window.innerWidth + 1,
    fontSize: body.fontSize,
    boxes: boxes,
    buttonOverlaps: btnOverlap,
    cardOverlaps: cardOverlap
  });
})()
'@
    $p = (Invoke-CdpEval $session $probeJs) | ConvertFrom-Json
    $shot = Save-CdpScreenshot $session (Join-Path $OutDir "viewport-$Skin-${Width}x${Height}@$Scale.png")
    $bmpSize = $null
    try {
        Add-Type -AssemblyName System.Drawing
        $img = [System.Drawing.Image]::FromFile($shot)
        $bmpSize = "$($img.Width)x$($img.Height)"
        $img.Dispose()
    }
    catch { $bmpSize = '（System.Drawing 不可用，未读像素尺寸）' }

    "--- $Skin ${Width}x${Height} @ dpr $Scale ---"
    "devicePixelRatio = $($p.dpr)（要求 $Scale）"
    "视口 = $($p.viewport -join 'x')  scrollWidth = $($p.scrollWidth)  横向滚动 = $($p.horizontalScroll)"
    "正文 font-size = $($p.fontSize)"
    "截图像素 = $bmpSize"
    foreach ($b in $p.boxes) {
        if ($b.missing) { "  $($b.id): 元素缺失"; continue }
        "  $($b.id): x=$($b.x) y=$($b.y) w=$($b.w) h=$($b.h) 越界=$($b.out)"
    }
    "按钮两两重叠 = $($p.buttonOverlaps)  卡片重叠 = $($p.cardOverlaps)"

    Test-E2eAssertion $session "dpr 真的变成了 $Scale" ([Math]::Abs($p.dpr - $Scale) -lt 0.01) "dpr=$($p.dpr)"
    Test-E2eAssertion $session '没有横向滚动条' ($p.horizontalScroll -eq $false) "scrollWidth=$($p.scrollWidth) viewport=$($p.viewport -join 'x')"
    Test-E2eAssertion $session '控制区元素不越界' (-not ($p.boxes | Where-Object { -not $_.missing -and $_.out })) (
        (($p.boxes | Where-Object { -not $_.missing -and $_.out } | ForEach-Object { $_.id }) -join ','))
    Test-E2eAssertion $session '四个按钮互不重叠' ($p.buttonOverlaps -eq 0) "overlaps=$($p.buttonOverlaps)"
    Test-E2eAssertion $session '前 6 张卡片互不重叠' ($p.cardOverlaps -eq 0) "overlaps=$($p.cardOverlaps)"

    Write-E2eSummary $session -OutDir $OutDir -Name "viewport-$Skin-${Width}x${Height}@$Scale"
}
finally {
    Stop-E2eBrowser $session
}
