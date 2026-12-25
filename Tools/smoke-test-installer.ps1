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
       本地没有 Inno Setup、又不想下 85 MB 安装包时用它验「启动这一段」。

.PARAMETER InstallerPath
    要验证的安装包（Inno Setup 生成的 .exe）.

.PARAMETER AppDir
    已经存在的程序目录（用于跳过安装/卸载的应用验证）.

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

    [string]$TargetDir = (Join-Path $env:TEMP 'cf-installer-smoke'),
    [string]$HealthUrl = 'http://127.0.0.1:5180/health',
    [int]$StartupTimeoutSeconds = 90,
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

    throw "$TimeoutSeconds 秒内 $HealthUrl 未返回 200"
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

    # 安装包里绝不能带爬取数据：带了说明 [Files] 的 Excludes 失效
    if (Test-Path (Join-Path $AppDir 'crawler_data')) {
        throw '安装目录里出现 crawler_data，安装包把开发机的爬取数据打进去了'
    }
}

$exe = Join-Path $AppDir $exeName
if (-not (Test-Path $exe)) {
    throw "程序目录里没有 $exeName：$AppDir"
}

Write-Step "启动：$exe"
$app = Start-Process -FilePath $exe -WorkingDirectory $AppDir -PassThru
Write-Host "    PID $($app.Id)"

try {
    Write-Step '等待健康检查'
    Wait-Health -Process $app -TimeoutSeconds $StartupTimeoutSeconds
} finally {
    if (-not $app.HasExited) {
        Write-Step '停止进程'
        $app.Kill()
        $app.WaitForExit(15000) | Out-Null
    }
}

if ($PSCmdlet.ParameterSetName -eq 'Installer' -and -not $KeepInstalled) {
    $uninstaller = Join-Path $AppDir 'unins000.exe'
    if (-not (Test-Path $uninstaller)) {
        throw '安装目录里没有 unins000.exe'
    }

    Write-Step '卸载'
    Start-Process -FilePath $uninstaller `
        -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' | Out-Null

    # Inno 的卸载器会把自己复制到临时目录再执行，原进程立刻返回，所以不能靠 -Wait
    $deadline = (Get-Date).AddSeconds(90)
    while ((Test-Path $exe) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
    }

    if (Test-Path $exe) {
        throw '卸载后主程序仍在磁盘上'
    }

    Write-Host '    主程序已移除'
}

Write-Step '冒烟通过'
exit 0
