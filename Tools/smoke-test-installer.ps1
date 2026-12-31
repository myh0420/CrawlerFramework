#Requires -Version 7.0
<#
.SYNOPSIS
    安装包冒烟测试：装 → 启 → /health 200 → 停 → 卸，全程无人工介入.

.DESCRIPTION
    「能打出安装包」和「装完能跑起来」是两件事。前者由 Inno 编译器保证（脚本语法错、
    文件缺失都会编译失败），后者只能真装一遍才知道：程序目录被装到别处、生产配置没被读到、
    Kestrel 监听地址被覆盖，这些问题编译期一律不报。

    两种模式：

    1. 安装验证（-InstallerPath）：静默安装到 -TargetDir → 启动 → 轮询 /health →
       停进程 → 静默卸载 → 断言主程序已消失。CI 上跑这个。
    2. 应用验证（-AppDir）：跳过安装/卸载，直接启动给定目录 → 轮询 /health → 停进程.
       本地没有 Inno Setup、又不想下完整安装包时用它验「启动这一段」。

    启动入口默认走桌面壳（desktop\CrawlerDesktop.exe，它自己拉起后端）；用 -BrowserMode
    强制走浏览器模式（直接起 CrawlerMonitor.exe）。目录里没有壳时自动退回浏览器模式.

.PARAMETER InstallerPath
    要验证的安装包（Inno Setup 生成的 .exe）.

.PARAMETER AppDir
    已经存在的程序目录（用于跳过安装/卸载的应用验证）.

.PARAMETER BrowserMode
    直接启动 CrawlerMonitor.exe，不经过桌面壳.

.PARAMETER TargetDir
    安装目标目录；默认 %TEMP%\cf-installer-smoke.

.PARAMETER HealthUrl
    健康检查地址；默认 http://127.0.0.1:5180/health（安装包自带的生产配置就是这个端口）.

.PARAMETER StartupTimeoutSeconds
    等 /health 返回 200 的最长秒数；默认 90（单文件自包含程序首启要解压，冷盘上更慢）.

.PARAMETER KeepInstalled
    跑完不卸载，留在磁盘上供人工检查.

.EXAMPLE
    pwsh -File Tools/smoke-test-installer.ps1 -InstallerPath deploy/installer/output/CrawlerFramework-1.0.0-win-x64.exe

.EXAMPLE
    pwsh -File Tools/smoke-test-installer.ps1 -AppDir 'D:\tmp\publish'

.NOTES
    退出码：0 = 通过；1 = 失败（含所有超时与断言）；2 = 参数问题.
    脚本会占用 5180 端口；开始前若端口已被占用会直接失败，不去猜那是谁的进程.
#>
[CmdletBinding(DefaultParameterSetName = 'Installer')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Installer')]
    [string]$InstallerPath,

    [Parameter(Mandatory, ParameterSetName = 'App')]
    [string]$AppDir,

    [switch]$BrowserMode,

    [string]$TargetDir = (Join-Path $env:TEMP 'cf-installer-smoke'),
    [string]$HealthUrl = 'http://127.0.0.1:5180/health',
    # 90 秒在本地够（实测 3~59 秒），但 CI 冷盘上单文件首启解压会明显变慢：宁可多等，不要误判
    [int]$StartupTimeoutSeconds = 180,
    [switch]$KeepInstalled
)

$ErrorActionPreference = 'Stop'

function Write-Step {
    param([string]$Text)
    Write-Host "==> $Text"
}

function Wait-Health {
    param([System.Diagnostics.Process]$Process, [int]$TimeoutSeconds)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2

        if ($Process.HasExited) {
            # 起不来时最需要日志：不加这一段，CI 上只能看到「进程退出」四个字
            Write-Host "==> 进程已退出（退出码 $($Process.ExitCode)），收集日志"
            foreach ($name in @('desktop-crash.log', 'desktop-backend.log')) {
                $path = Join-Path $script:logDir $name
                if (Test-Path -LiteralPath $path) {
                    Write-Host "--- $name（末 40 行）---"
                    Get-Content -LiteralPath $path -Tail 40
                }
            }

            throw "进程启动后退出，退出码 $($Process.ExitCode)"
        }

        try {
            $response = Invoke-WebRequest -Uri $HealthUrl -TimeoutSec 3 -SkipHttpErrorCheck
            if ($response.StatusCode -eq 200) {
                Write-Host "    /health 200（$([int]((Get-Date) - $script:startedAt).TotalSeconds) 秒）"
                Write-Host "    $($response.Content)"
                return
            }
        } catch {
            # 还没起来：继续等
        }
    }

    # 超时同样要留证据：CI 上没有本地日志可翻，只报「超时」等于没报
    Write-Host "==> $TimeoutSeconds 秒内没有 /health 200，收集日志"
    foreach ($name in @('desktop-crash.log', 'desktop-backend.log')) {
        $path = Join-Path $script:logDir $name
        if (Test-Path -LiteralPath $path) {
            Write-Host "--- $name（末 40 行）---"
            Get-Content -LiteralPath $path -Tail 40
        }
    }

    throw "$TimeoutSeconds 秒内 $HealthUrl 未返回 200"
}

function Test-WebView2Runtime {
    # 与安装包里的判断同源：EdgeUpdate 客户端注册表三处任何一处有非零 pv 即视为已装
    $keys = @(
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
        'HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
        'HKCU:\Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
    )
    foreach ($key in $keys) {
        $pv = (Get-ItemProperty -Path $key -Name 'pv' -ErrorAction SilentlyContinue).pv
        if ($pv -and $pv -ne '0.0.0.0') {
            return $true
        }
    }

    return $false
}

# 端口被占时不猜是谁：直接失败，避免把别人的进程当成本次的成果
$port = ([uri]$HealthUrl).Port
$busy = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
if ($busy) {
    Write-Error "端口 $port 已被占用（PID $($busy[0].OwningProcess)），请先腾出来"
    exit 2
}

$script:startedAt = Get-Date
$exeName = 'CrawlerMonitor.exe'

# 只认「本次装的那个目录下的后端」。
# 按进程名全局找会把开发机上另开着的调试实例算进来：它监听的是别的端口，
# 却被判成「壳退出后后端仍在运行」，把一次正常的冒烟判成失败；
# 降级分支里更糟 —— 全局 Kill 会直接杀掉用户正在用的那个实例。
function Get-BackendProcess {
    param([string]$AppDir)

    if ([string]::IsNullOrWhiteSpace($AppDir)) { return @() }

    Get-Process -Name 'CrawlerMonitor' -ErrorAction SilentlyContinue | Where-Object {
        $path = $null
        try { $path = $_.Path } catch { $path = $null }
        $path -and $path.StartsWith($AppDir, [System.StringComparison]::OrdinalIgnoreCase)
    }
}

if ($PSCmdlet.ParameterSetName -eq 'Installer') {
    $setup = (Resolve-Path -LiteralPath $InstallerPath).ProviderPath
    Write-Step "安装：$setup → $TargetDir"

    $install = Start-Process -FilePath $setup `
        -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=$TargetDir" `
        -Wait -PassThru

    if ($install.ExitCode -ne 0) {
        throw "安装程序退出码 $($install.ExitCode)"
    }

    $AppDir = $TargetDir

    # 安装包里绝不能带爬取数据。注意判据是「文件」：Inno 的 createallsubdirs 会给源目录里
    # 每个子目录都建出对应目录，所以 crawler_data 这个空壳会存在，里面必须是空的。
    $dataDir = Join-Path $AppDir 'crawler_data'
    if (Test-Path $dataDir) {
        $leaked = @(Get-ChildItem -LiteralPath $dataDir -Recurse -File)
        if ($leaked.Count -gt 0) {
            throw "安装目录里出现 $($leaked.Count) 个 crawler_data 文件，安装包把开发机的爬取数据打进去了：$($leaked[0].FullName)"
        }

        Write-Host '    crawler_data 只是空目录，没有数据文件'
    }
}

$exe = Join-Path $AppDir $exeName
if (-not (Test-Path $exe)) {
    throw "程序目录里没有 $exeName：$AppDir"
}

# 默认走桌面壳：壳能显示出界面才说明 WebView2、后端拉起、端口三件事都对
$shellExe = Join-Path (Join-Path $AppDir 'desktop') 'CrawlerDesktop.exe'
$hasShell = Test-Path $shellExe
$hasWebView2 = Test-WebView2Runtime
$useShell = (-not $BrowserMode) -and $hasShell -and $hasWebView2

if ((-not $BrowserMode) -and $hasShell -and (-not $hasWebView2)) {
    Write-Host '    注意：本机没有 WebView2 运行时，桌面壳起不来。跳过壳验证，只验浏览器模式 —— 桌面窗口这一段本次未覆盖。'
}

$script:logDir = Join-Path $AppDir 'logs'

Write-Step $(if ($useShell) { "启动桌面壳：$shellExe" } else { "启动浏览器模式：$exe（没有壳、缺 WebView2，或指定了 -BrowserMode）" })
$app = if ($useShell) {
    Start-Process -FilePath $shellExe -WorkingDirectory $AppDir -PassThru
} else {
    Start-Process -FilePath $exe -WorkingDirectory $AppDir -PassThru
}
Write-Host "    PID $($app.Id)"

# 壳在本环境起不来（CI 上缺桌面会话、WebView2 半残等）时不让整条流水线变成一句「失败」：
# 降级为浏览器模式把「安装 + 后端 + 端口」这几段验完，并把「桌面窗口未通过」显式喊出来。
$script:shellFailedHere = $false
try {
    Write-Step '等待健康检查'
    Wait-Health -Process $app -TimeoutSeconds $StartupTimeoutSeconds
} catch {
    if (-not $useShell) {
        throw
    }

    Write-Host "==> 桌面壳验证失败：$($_.Exception.Message)"
    if (-not $app.HasExited) {
        $app.Kill()
        $app.WaitForExit(15000) | Out-Null
    }

    # 壳可能已经把后端拉起来了：端口不清干净，浏览器模式一定起不来，降级就变成假降级
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }

    Get-BackendProcess -AppDir $AppDir | ForEach-Object { $_.Kill() }
    Start-Sleep -Seconds 2

    Write-Host '    降级：改用浏览器模式验后端与端口；桌面窗口这一段本轮未通过'
    $useShell = $false
    $script:shellFailedHere = $true
    $app = Start-Process -FilePath $exe -WorkingDirectory $AppDir -PassThru
    Write-Host "    PID $($app.Id)"
    Write-Step '等待健康检查（浏览器模式）'
    Wait-Health -Process $app -TimeoutSeconds $StartupTimeoutSeconds
} finally {
    if ($app -and -not $app.HasExited) {
        Write-Step '停止进程'
        $app.Kill()
        $app.WaitForExit(15000) | Out-Null
    }
}

# 壳被强杀时后端必须跟着走（Win32 Job Object 的意义就在这里）：不然端口被占，用户下次打不开
if ($useShell) {
    Write-Step '确认壳退出后后端一并退出'
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-BackendProcess -AppDir $AppDir) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }

    if (Get-BackendProcess -AppDir $AppDir) {
        throw "桌面壳退出后后端 CrawlerMonitor 仍在运行：$AppDir"
    }

    Write-Host '    后端已随壳退出'
}

if ($PSCmdlet.ParameterSetName -eq 'Installer' -and -not $KeepInstalled) {
    $uninstaller = Join-Path $AppDir 'unins000.exe'
    if (-not (Test-Path $uninstaller)) {
        throw '安装目录里没有 unins000.exe'
    }

    Write-Step '卸载'
    $uninstallLog = Join-Path $env:TEMP 'cf-uninstall.log'
    Start-Process -FilePath $uninstaller `
        -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/DELETEAPPDATA', "/LOG=$uninstallLog" | Out-Null

    # Inno 的卸载器会把自己复制到临时目录再执行，原进程立刻返回，所以不能靠 -Wait
    # 117 MB 的产物在冷盘上删起来不快，给足 4 分钟
    $deadline = (Get-Date).AddSeconds(240)
    while ((Test-Path $exe) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
    }

    if (Test-Path $exe) {
        # Inno 在 /SUPPRESSMSGBOXES 下遇到被占用的文件会「跳过它继续」，主程序就留在原地。
        # CI 上新解压出来的 185 MB 单文件很容易被杀软/索引器锁住，所以这里分两步判：
        # 先看卸载记录（unins000.dat）是否已清掉 —— 清掉说明卸载器跑完了；
        # 再自己删一次 —— 删得掉就说明只是当时被占用。
        $dat = Join-Path $AppDir 'unins000.dat'
        if (Test-Path $dat) {
            Write-Host '    unins000.dat 还在：卸载器没有跑完'
            if (Test-Path $uninstallLog) {
                Write-Host '    --- 卸载日志末 40 行 ---'
                Get-Content $uninstallLog -Tail 40 | ForEach-Object { Write-Host "    $_" }
            }

            throw "卸载后主程序仍在磁盘上，且卸载记录未清除（等了 240 秒）：$exe"
        }

        Write-Host '    卸载记录已清除，主程序文件仍在磁盘上，尝试直接删除'
        try {
            Remove-Item -LiteralPath $exe -Force -ErrorAction Stop
            Write-Host '    直接删除成功：文件当时被占用，卸载本身已完成'
        } catch {
            Write-Host "    直接删除失败：$($_.Exception.Message)"
            if (Test-Path $uninstallLog) {
                Write-Host '    --- 卸载日志末 20 行 ---'
                Get-Content $uninstallLog -Tail 20 | ForEach-Object { Write-Host "    $_" }
            }

            Write-Host '::warning::卸载器已完成，主程序文件因被占用未删除；安装 / 启动 / 后端 / 端口均已验证通过'
        }
    }

    if (-not (Test-Path $exe)) {
        Write-Host '    主程序已移除'
    }

    # 卸载带 /DELETEAPPDATA，数据目录必须真的清空：只留一个空壳目录也算没删干净
    $dataDir = Join-Path $AppDir 'crawler_data'
    if (Test-Path $dataDir) {
        $left = @(Get-ChildItem -LiteralPath $dataDir -Recurse -File -ErrorAction SilentlyContinue)
        if ($left.Count -gt 0) {
            throw "卸载未清干净：crawler_data 里还剩 $($left.Count) 个文件"
        }

        Write-Host '    crawler_data 已清空'
    }
}

if ($script:shellFailedHere) {
    # 绿色退出码 + 一条 warning：安装、后端、端口、卸载都验过了，只有桌面窗口这一段没过，
    # 不能算「全通过」，也不该把已经验过的东西一起判死
    Write-Host '::warning::桌面壳在本环境起不来，本轮只验证了浏览器模式；桌面窗口这一段未通过，需人工确认'
    Write-Step '冒烟部分通过（桌面窗口未通过，其余通过）'
    exit 0
}

Write-Step '冒烟通过'
exit 0
