#Requires -Version 7.0
<#
.SYNOPSIS
    提交前扫「本机标识」：绝对路径里的账户名、看起来像真凭据的赋值、私钥块.

.DESCRIPTION
    仓库是公开的，所以「文档里贴实测证据」这件事从写作风格变成了发布问题：
    证明力最强的那种写法（命令 + 真实路径 + 真实账户名）恰好也是泄漏本机信息的入口。

    这个脚本只做一件事：把已跟踪的文本文件按几条规则过一遍，命中就列出来并以退出码 1 结束。
    它不修改任何文件，也不联网。

    在 CI 上跑的是「不依赖具体用户名」的通用规则（绝对路径里的账户名、凭据赋值、私钥头）；
    本机跑时用 -UserNames 再把当前账户名当字面量搜一遍 —— 这一条只有本机才能做，因为
    runner 上的用户名是 runneradmin，跟作者的机器无关。

.PARAMETER Root
    仓库根目录；默认当前目录.

.PARAMETER UserNames
    额外按字面量搜索的账户名（本机跑时传 $env:USERNAME）.

.PARAMETER AllowlistPath
    允许清单路径；默认 <Root>/Tools/local-identifier-allowlist.txt.
    格式：<路径 glob>|<规则名或 *>|<说明>，每行一条，# 开头为注释.

.EXAMPLE
    pwsh -File Tools/scan-local-identifiers.ps1 -UserNames $env:USERNAME

.NOTES
    退出码：0 = 干净；1 = 有命中；2 = 环境问题（不在 git 仓库里等）.
#>
[CmdletBinding()]
param(
    [string]$Root = (Get-Location).Path,
    [string[]]$UserNames = @(),
    [string]$AllowlistPath
)

$ErrorActionPreference = 'Stop'

# 一律用绝对路径：pwsh 在 Linux 上对 "./.文件" 这种以点开头的相对路径，
# Test-Path 说存在、Get-Item 却说找不到（GitHub Actions 上就是这样炸的）。
# 后面所有存在性/大小判断改用 .NET IO API，绕开这层解析。
$Root = (Resolve-Path -LiteralPath $Root).ProviderPath

# 参与扫描的文本扩展名：只扫会被人读、也可能被人贴证据的文件
$textExtensions = @(
    '.cs', '.csproj', '.sln', '.props', '.targets', '.json', '.jsonc',
    '.md', '.txt', '.yml', '.yaml', '.xml', '.config',
    '.html', '.css', '.js', '.ts', '.ps1', '.psm1', '.sh', '.bat', '.cmd',
    '.py', '.sql', '.dockerfile', '.gitignore', '.gitattributes', '.editorconfig'
)

# 无扩展名但确实是文本的文件
$textFileNames = @('.gitignore', '.gitattributes', '.dockerignore', '.editorconfig', 'Dockerfile')

# 规则表：名字只用于输出与允许清单，模式不区分大小写
$rules = [ordered]@{
    'win-user-path'   = 'C:\\Users\\(?!<|&lt;|%|\$|\{)[A-Za-z0-9._-]{2,}'

    # (?-i) 关闭大小写折叠：ASP.NET 的 /Home/ErrorStats 是控制器路由，不是家目录
    'posix-home'      = '(?-i)/home/(?!user\b|<|&lt;|\$)[a-z0-9._-]{2,}'

    # 右值必须是被引号包住的字面量：`Password = password`、`ApiKey = ReadString` 是代码，
    # 不是凭据；而 `"password": "abc12345"` 与 `Password=abc12345` 才是要抓的东西
    'secret-assign'   = '(?i)["'']?(?:password|passwd|pwd|api[_-]?key|apikey|access[_-]?token|client[_-]?secret)\b["'']?\s*[=:]\s*["''](?!<|&lt;|%|\$|\*{3}|x{3,}|your|example|placeholder|ci_only|dummy|sample)[^"''\r\n]{8,}["'']'
    'api-key-literal' = '\bsk-[A-Za-z0-9]{20,}'
    'bearer-literal'  = '(?i)\bBearer\s+[A-Za-z0-9\-._~+/]{24,}'
    'mongodb-cred'    = '(?i)mongodb(?:\+srv)?://[^/\s:@]+:[^@\s]+@'
    'private-key'     = '-----BEGIN [A-Z ]*PRIVATE KEY-----'
}

# 当前脚本自己会命中（规则文本里就写着这些模式），明确跳过
# 允许清单同理：它逐字写着 "C:\Users\..." 与 "API_KEY = ..." 这些样例
$selfName = 'scan-local-identifiers.ps1'

if (-not [System.IO.Directory]::Exists([System.IO.Path]::Combine($Root, '.git'))) {
    Write-Error "不是 git 仓库根目录：$Root"
    exit 2
}

if (-not $AllowlistPath) {
    $AllowlistPath = Join-Path $Root 'Tools/local-identifier-allowlist.txt'
}

# 解析允许清单：glob + 规则名（* 表示该文件全部规则放行）
$allowlist = @()
if ([System.IO.File]::Exists($AllowlistPath)) {
    foreach ($raw in [System.IO.File]::ReadAllLines($AllowlistPath)) {
        $line = $raw.Trim()
        if (-not $line -or $line.StartsWith('#')) { continue }

        $parts = $line.Split('|')
        if ($parts.Length -lt 2) { continue }

        $allowlist += [pscustomobject]@{
            Glob  = $parts[0].Trim()
            Rule  = $parts[1].Trim()
            Note  = if ($parts.Length -ge 3) { $parts[2].Trim() } else { '' }
        }
    }
}

# 本机账户名作为额外的字面量规则（只有本机跑才有意义）
$literalRules = [ordered]@{}
foreach ($name in $UserNames) {
    $trimmed = ($name ?? '').Trim()
    if ($trimmed.Length -lt 3) { continue }

    # 太常见的短名字会把半仓库都命中：要求至少 3 个字符，且不做子串误伤式的短词搜索
    $literalRules["local-username:$trimmed"] = [regex]::Escape($trimmed)
}

$allRules = [ordered]@{}
foreach ($key in $rules.Keys) { $allRules[$key] = $rules[$key] }
foreach ($key in $literalRules.Keys) { $allRules[$key] = $literalRules[$key] }

function Test-Allowlisted {
    param([string]$RelativePath, [string]$RuleName)

    foreach ($entry in $allowlist) {
        if ($entry.Glob -ne '*') {
            if (-not ($RelativePath -like $entry.Glob)) { continue }
        }

        if ($entry.Rule -eq '*' -or $entry.Rule -eq $RuleName) { return $true }
    }

    return $false
}

# 只扫已跟踪文件：未跟踪的临时产物不该影响判定
# core.quotePath=false：git 默认把非 ASCII 路径转义成八进制并加引号，
# Windows 上看不出来，Linux 上 4 个中文名文件会因此全部「不存在」而被静默漏扫
$tracked = & git -C $Root -c core.quotePath=false ls-files 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Error "git ls-files 失败：$Root"
    exit 2
}

$allowlistLeaf = [System.IO.Path]::GetFileName($AllowlistPath)
$findings = [System.Collections.Generic.List[object]]::new()
$scanned = 0

foreach ($relative in $tracked) {
    if ([string]::IsNullOrWhiteSpace($relative)) { continue }

    $leaf = [System.IO.Path]::GetFileName($relative)
    $extension = [System.IO.Path]::GetExtension($relative).ToLowerInvariant()

    $isText = $textExtensions -contains $extension -or $textFileNames -contains $leaf
    if (-not $isText) { continue }
    if ($leaf -eq $selfName) { continue }
    if ($leaf -eq $allowlistLeaf) { continue }

    $full = [System.IO.Path]::Combine($Root, $relative)
    if (-not [System.IO.File]::Exists($full)) { continue }

    # 单文件超过 2MB 的文本（压缩过的 JS、巨型清单）跳过：它们不是人写的证据
    if ([System.IO.FileInfo]::new($full).Length -gt 2MB) { continue }

    $scanned++
    $lineNumber = 0
    foreach ($line in [System.IO.File]::ReadAllLines($full)) {
        $lineNumber++

        foreach ($ruleName in $allRules.Keys) {
            if ($line -notmatch $allRules[$ruleName]) { continue }
            if (Test-Allowlisted -RelativePath $relative -RuleName $ruleName) { continue }

            $match = [regex]::Match($line, $allRules[$ruleName], 'IgnoreCase')
            $snippet = if ($match.Success) { $match.Value } else { '' }
            if ($snippet.Length -gt 80) { $snippet = $snippet.Substring(0, 80) + '…' }

            $findings.Add([pscustomobject]@{
                Path    = $relative
                Line    = $lineNumber
                Rule    = $ruleName
                Snippet = $snippet
            })
        }
    }
}

Write-Host "扫描完成：$scanned 个已跟踪文本文件，规则 $($allRules.Count) 条，命中 $($findings.Count) 处。"

if ($findings.Count -eq 0) {
    Write-Host '未发现本机标识。'
    exit 0
}

Write-Host ''
foreach ($finding in $findings) {
    # 输出故意只给相对路径与片段：这个脚本自己的输出也会被贴进 issue 或日志
    Write-Host ("{0}:{1}: [{2}] {3}" -f $finding.Path, $finding.Line, $finding.Rule, $finding.Snippet)
}

Write-Host ''
Write-Host '处理办法：改写成占位符（<当前用户> / <path> / ***）；确属正当用途的写进 Tools/local-identifier-allowlist.txt。'
exit 1
