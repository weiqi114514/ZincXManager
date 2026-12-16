#Requires -Version 7.0
<#
ZXM 打包公共模块：版本解析、路径约定、publish 调用、zip 生成、Fastout 镜像、结果表。
由 _pack-zip.ps1 / _pack-msi.ps1 / _pack-zxmm.ps1 点源载入，不单独运行。

目录约定（全部相对脚本自身位置，可用参数或环境变量改到别处）：
  out\<版本>\      交付产物（累积，换版本新建，旧版本保留）        -OutRoot    / ZXM_PACK_OUT
  Fastout\         按桌面「产物」样式组织的解包目录（每次重建）    -FastRoot   / ZXM_PACK_FAST
  .work\           编译中间物与日志（可随时删）                    -WorkRoot   / ZXM_PACK_WORK

版本号唯一来源：ZincXManagerServer\ZincXManagerServer.csproj 的 InformationalVersion，去掉 +提交哈希。
#>

$ErrorActionPreference = 'Stop'

$script:PackRoot     = $PSScriptRoot
$script:RepoRoot     = Split-Path $script:PackRoot -Parent
$script:OfficialRoot = Join-Path (Split-Path $script:RepoRoot -Parent) 'ZincXManager-Official'
$script:ModRoot      = Join-Path $script:RepoRoot 'ZincXManagerMod'
$script:OutRoot      = if ($env:ZXM_PACK_OUT)  { $env:ZXM_PACK_OUT }  else { Join-Path $script:PackRoot 'out' }
$script:FastRoot     = if ($env:ZXM_PACK_FAST) { $env:ZXM_PACK_FAST } else { Join-Path $script:PackRoot 'Fastout' }
$script:WorkRoot     = if ($env:ZXM_PACK_WORK) { $env:ZXM_PACK_WORK } else { Join-Path $script:PackRoot '.work' }
$script:LogDir       = Join-Path $script:WorkRoot 'logs'
$script:Warnings     = [System.Collections.Generic.List[string]]::new()
$script:Results      = [System.Collections.Generic.List[object]]::new()

# 入口脚本想改输出位置就调它（参数优先于环境变量，相对路径按调用者的当前目录解析）
function Set-PackRoots {
    param([string]$OutRoot, [string]$FastRoot, [string]$WorkRoot)
    if ($OutRoot)  { $script:OutRoot  = [IO.Path]::GetFullPath($OutRoot) }
    if ($FastRoot) { $script:FastRoot = [IO.Path]::GetFullPath($FastRoot) }
    if ($WorkRoot) { $script:WorkRoot = [IO.Path]::GetFullPath($WorkRoot) }
    $script:LogDir = Join-Path $script:WorkRoot 'logs'
    foreach ($d in @($script:OutRoot, $script:FastRoot, $script:WorkRoot, $script:LogDir,
                     (Join-Path $script:WorkRoot 'tmp'), (Join-Path $script:WorkRoot 'artifacts'),
                     (Join-Path $script:WorkRoot 'publish'))) {
        if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
    }
}

# 默认目录先建好；入口脚本给了 -OutRoot 等参数会再调一次 Set-PackRoots
Set-PackRoots

# MSBuild 写临时文件要可写目录，指到本机 %TEMP% 会 MSB1025
$env:TEMP = Join-Path $script:WorkRoot 'tmp'
$env:TMP  = $env:TEMP
# 不留常驻 MSBuild 节点，否则打包结束后 dotnet 进程不归零
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'

# ---------------- 输出 ----------------
function Step([string]$text) {
    Write-Host ""
    Write-Host ("=> " + $text) -ForegroundColor Cyan
}
function Info([string]$text) { Write-Host ("   " + $text) -ForegroundColor DarkGray }
function Ok([string]$text)   { Write-Host ("   " + $text) -ForegroundColor Green }
function Bad([string]$text)  { Write-Host ("   " + $text) -ForegroundColor Red }
function Warn([string]$text) {
    Write-Host ("   ! " + $text) -ForegroundColor Yellow
    $script:Warnings.Add($text) | Out-Null
}

# ---------------- 前置 ----------------
function Assert-DotnetIdle {
    param([int]$WaitMinutes = 10)
    $deadline = (Get-Date).AddMinutes($WaitMinutes)
    while ($true) {
        $procs = @(Get-Process dotnet -ErrorAction SilentlyContinue)
        if ($procs.Count -eq 0) { return }
        if ((Get-Date) -ge $deadline) {
            throw "有 $($procs.Count) 个 dotnet 进程在跑（可能有别的构建在并行），等了 $WaitMinutes 分钟仍没结束"
        }
        Step "有 $($procs.Count) 个 dotnet 进程在跑，等它们结束（最多 $WaitMinutes 分钟）"
        Start-Sleep -Seconds 20
    }
}
function Assert-Toolchain {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '找不到 dotnet，PATH 里没有 .NET SDK' }
    if (-not (Test-Path $script:RepoRoot)) { throw "找不到主仓：$($script:RepoRoot)" }
}

# ---------------- 版本 ----------------
function Get-ProjectInformationalVersion([string]$projectPath) {
    if (-not (Test-Path $projectPath)) { return $null }
    $t = [IO.File]::ReadAllText($projectPath)
    $m = [regex]::Match($t, '<InformationalVersion>([^<]*)</InformationalVersion>')
    if (-not $m.Success) { return $null }
    return ($m.Groups[1].Value -replace '\+.*$', '').Trim()
}

# 返回 @{ Version='b0.5.1'; Numeric='0.5.1'; Drift=@(...) }
function Resolve-ZxmVersion {
    param([string]$Override)

    $map = [ordered]@{
        ZXMS  = Join-Path $script:RepoRoot     'ZincXManagerServer\ZincXManagerServer.csproj'
        ZXMC  = Join-Path $script:RepoRoot     'ZincXManagerClient\ZincXManagerClient.csproj'
        ZXMSH = Join-Path $script:RepoRoot     'ZincXManagerShared\ZincXManagerShared.csproj'
        CHAT  = Join-Path $script:RepoRoot     'ZincXManagerChat\ZincXManagerChat.csproj'
        Tests = Join-Path $script:RepoRoot     'tests\ZincXManagerTests\ZincXManagerTests.csproj'
        ZXMOS = Join-Path $script:OfficialRoot 'ZincXManagerOServer\ZincXManagerOServer.csproj'
        ZXMTL = Join-Path $script:OfficialRoot 'ZincXManagerLicTool\ZincXManagerLicTool.csproj'
    }

    $seen = [ordered]@{}
    $drift = [System.Collections.Generic.List[string]]::new()
    foreach ($k in $map.Keys) {
        $v = Get-ProjectInformationalVersion $map[$k]
        if ($null -eq $v) { $drift.Add("$k 读不到 InformationalVersion") | Out-Null; continue }
        $seen[$k] = $v
    }
    if ($seen.Count -eq 0) { throw '七个项目都读不到 InformationalVersion，版本号无法确定' }

    $version = if ($Override) { $Override } else { $seen['ZXMS'] }
    if (-not $version) { throw 'ZXMS 的 InformationalVersion 为空，用 -Version 显式指定' }
    if ($version -notmatch '^[a-z]*\d+\.\d+\.\d+[a-z]?$') { throw "版本号 $version 不是 [类型]大.中.小[极小] 形态" }

    foreach ($k in $seen.Keys) {
        if ($seen[$k] -ne $version) { $drift.Add("$k = $($seen[$k])") | Out-Null }
    }
    $numeric = $version -replace '^[a-z]+', ''
    return [pscustomobject]@{ Version = $version; Numeric = $numeric; Seen = $seen; Drift = $drift }
}

# ---------------- 路径 ----------------
function Get-PlatformDir([string]$rid) {
    switch -Regex ($rid) {
        '^win-'        { return 'win' }
        '^linux-'      { return 'linux' }
        '^osx-|^macOS-' { return 'macOS' }
    }
    throw "认不出的 RID：$rid"
}

function Get-RidLabel([string]$rid) {
    $arch = ($rid -split '-')[1]
    return "$(Get-PlatformDir $rid)-$arch"
}

function Get-BundleName([string]$product, $version, [string]$rid) {
    $label = Get-RidLabel $rid
    switch ($product) {
        'ZXMC' {
            # 客户端更新器只认文件名含 portable 的 zip，win-x64 保留 portable 字样
            if ($rid -eq 'win-x64') { return "ZincXManagerClient-$version-$label-portable.zip" }
            return "ZincXManagerClient-$version-$label.zip"
        }
        'ZXMOS' { return "ZincXManagerOServer-$version-$label.zip" }
        'ZXMS'  { return "ZincXManagerServer-$version-$label.zip" }
        'ZXMTL' { return "ZincXManagerLicTool-$version-$label.zip" }
        'Tests' { return "ZincXManagerTests-$version-$label.zip" }
    }
    throw "没有产品 $product 的命名规则"
}

# ---------------- publish ----------------
function Invoke-ZxmPublish {
    param(
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$Rid,
        [Parameter(Mandatory)][string]$OutDir,
        [hashtable]$Props = @{},
        [string]$Framework = 'net10.0',
        [switch]$FrameworkDependent,
        [string]$Label
    )
    if (-not [IO.Path]::IsPathRooted($Project)) { $Project = Join-Path $script:RepoRoot $Project }
    if (-not (Test-Path $Project)) { throw "项目文件不存在：$Project" }
    $tag = if ($Label) { $Label } else { "$([IO.Path]::GetFileNameWithoutExtension($Project))-$Rid" }
    $log = Join-Path $script:LogDir "$tag.log"
    if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }

    $argv = @('publish', $Project, '-c', 'Release')
    if ($Framework) { $argv += @('-f', $Framework) }
    $argv += @('-r', $Rid)
    if (-not $FrameworkDependent) { $argv += @('--self-contained', 'true') }
    foreach ($k in $Props.Keys) { $argv += "-p:$k=$($Props[$k])" }
    $argv += @('--artifacts-path', (Join-Path $script:WorkRoot "artifacts\$tag"))
    $argv += @('-o', $OutDir, '--nologo', '-v', 'minimal')

    Info ("dotnet " + ($argv -join ' '))
    $out = & dotnet @argv 2>&1
    $code = $LASTEXITCODE
    ($out | Out-String) | Set-Content -Path $log -Encoding utf8
    if ($code -ne 0) {
        $tail = ($out | Select-Object -Last 25) -join "`n"
        return [pscustomobject]@{ Ok = $false; Code = $code; Log = $log; Tail = $tail }
    }
    return [pscustomobject]@{ Ok = $true; Code = 0; Log = $log; Tail = '' }
}

# ZXMS 的 Roslyn 引用集：再 publish 一次不开单文件，取里面的框架与依赖 dll
function New-ZxmsLibSet {
    param([string]$Rid, [string]$Tag)
    $src = Join-Path $script:WorkRoot "libsrc\$Tag"
    $r = Invoke-ZxmPublish -Project 'ZincXManagerServer\ZincXManagerServer.csproj' -Rid $Rid -OutDir $src `
            -Props @{ PublishAot = 'false'; PublishSingleFile = 'false' } -Label "$Tag-libsrc"
    if (-not $r.Ok) { throw "ZXMS 引用集发布失败：$($r.Tail)" }

    # lib\ 是插件编译用的托管引用集：只放托管程序集，native 运行时库（coreclr / hostfxr / msquic …）
    # 对 Roslyn 没用，混进来只让包大 8 MB 并让条目数对不上归档
    $native = @('coreclr', 'clrjit', 'clrgc', 'clrgcexp', 'clretwrc', 'hostfxr', 'hostpolicy',
                'mscordaccore', 'mscordbi', 'mscorrc', 'msquic', 'system.io.compression.native',
                'microsoft.diasymreader.native', 'mscordac')
    $dlls = @(Get-ChildItem $src -File -Filter *.dll | Where-Object {
        $n = $_.Name
        if ($n -like 'ZincXManager*' -or $n -like '*.r2r.dll') { return $false }
        $low = $n.ToLowerInvariant()
        foreach ($p in $native) { if ($low.StartsWith($p)) { return $false } }
        return $true
    })
    if ($dlls.Count -lt 150) { throw "ZXMS 引用集只有 $($dlls.Count) 个 dll（应 >=150），打包不可用" }
    return $dlls
}

# ---------------- WSL 交叉构建 ----------------
# AOT 不能跨操作系统：Windows 上 publish -r linux-x64 直接报
# "Cross-OS native compilation is not supported"，只能进 WSL 用 Linux 版 SDK 编。
function Get-WslDistro { if ($env:ZXM_WSL_DISTRO) { return $env:ZXM_WSL_DISTRO }; return 'Ubuntu' }

function To-WslPath([string]$path) {
    $full = [IO.Path]::GetFullPath($path)
    return '/mnt/' + $full.Substring(0, 1).ToLower() + ($full.Substring(2) -replace '\\', '/')
}

function Invoke-ZxmPublishWsl {
    param(
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$Rid,
        [Parameter(Mandatory)][string]$OutDir,
        [hashtable]$Props = @{},
        [string]$Framework = 'net10.0',
        [string]$Label
    )
    if (-not [IO.Path]::IsPathRooted($Project)) { $Project = Join-Path $script:RepoRoot $Project }
    if (-not (Test-Path $Project)) { throw "项目文件不存在：$Project" }
    $tag = if ($Label) { $Label } else { "$([IO.Path]::GetFileNameWithoutExtension($Project))-$Rid-wsl" }
    $log = Join-Path $script:LogDir "$tag.log"
    if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

    # artifacts 放 WSL 原生盘：/mnt 上是 drvfs，ILCompiler 中间物写这里会慢一个量级
    $wslArc = "/tmp/zxm-arc/$tag"
    $parts = @("-c Release", "-f $Framework", "-r $Rid", '--self-contained true')
    foreach ($k in $Props.Keys) { $parts += "-p:$k=$($Props[$k])" }
    $parts += "--artifacts-path '$wslArc'"
    $cmd = "rm -rf '$wslArc' && dotnet publish '$(To-WslPath $Project)' " + ($parts -join ' ') +
           " -o '$(To-WslPath $OutDir)' --nologo -v minimal"

    Info "wsl($(Get-WslDistro)) dotnet publish -r $Rid"
    $out = & wsl -d (Get-WslDistro) -- bash -lc $cmd 2>&1
    $code = $LASTEXITCODE
    ($out | Out-String) | Set-Content -Path $log -Encoding utf8
    if ($code -ne 0) {
        $tail = ($out | Select-Object -Last 25) -join "`n"
        return [pscustomobject]@{ Ok = $false; Code = $code; Log = $log; Tail = $tail }
    }
    return [pscustomobject]@{ Ok = $true; Code = 0; Log = $log; Tail = '' }
}

# ---------------- zip ----------------
# Linux/macOS 的 zip 必须带 Unix 权限位，否则解包后主程序没有执行权。
# WSL 里没有 zip/unzip，用 python3 zipfile 显式写 external_attr，写完立刻解包 stat 自证。
$script:ZipWslPy = @'
import sys, os, json, time, stat, zipfile, fnmatch
src, dst, excludes, execs, toplevel, verify = sys.argv[1], sys.argv[2], json.loads(sys.argv[3]), json.loads(sys.argv[4]), sys.argv[5] == '1', sys.argv[6]
# 单元素数组会被 ConvertTo-Json 摊成裸字符串，这里统一兜回来
if isinstance(excludes, str): excludes = [excludes]
if isinstance(execs, str): execs = [execs]
execs = set(execs)
files = []
for root, _dirs, names in os.walk(src):
    for name in names:
        full = os.path.join(root, name)
        rel = os.path.relpath(full, src).replace(os.sep, '/')
        base = rel.rsplit('/', 1)[-1]
        if any(fnmatch.fnmatch(rel, p) or fnmatch.fnmatch(base, p) for p in excludes):
            continue
        if toplevel and '/' in rel:
            continue
        files.append((full, rel))
files.sort(key=lambda x: x[1])
with zipfile.ZipFile(dst, 'w', zipfile.ZIP_DEFLATED) as z:
    for full, rel in files:
        zi = zipfile.ZipInfo(rel)
        zi.compress_type = zipfile.ZIP_DEFLATED
        zi.external_attr = (stat.S_IFREG | (0o755 if rel in execs else 0o644)) << 16
        zi.date_time = time.localtime(os.path.getmtime(full))[:6]
        with open(full, 'rb') as fsrc, z.open(zi, 'w') as fdst:
            while True:
                chunk = fsrc.read(1 << 20)
                if not chunk:
                    break
                fdst.write(chunk)
print('ZIP %d %d' % (os.path.getsize(dst), len(files)))
os.makedirs(verify, exist_ok=True)
# zipfile.extract 不还原权限，这里按 external_attr 手写再 chmod，等于模拟 unzip 的真实解包
with zipfile.ZipFile(dst) as z:
    for rel in sorted(execs):
        try:
            info = z.getinfo(rel)
        except KeyError:
            print('MODE MISSING %s' % rel)
            continue
        target = os.path.join(verify, rel)
        parent = os.path.dirname(target)
        if parent:
            os.makedirs(parent, exist_ok=True)
        with z.open(rel) as fsrc, open(target, 'wb') as fdst:
            while True:
                chunk = fsrc.read(1 << 20)
                if not chunk:
                    break
                fdst.write(chunk)
        stored = (info.external_attr >> 16) & 0o777
        os.chmod(target, stored)
        mode = stat.S_IMODE(os.stat(target).st_mode)
        print('MODE %o %s stored=%o' % (mode, rel, stored))
'@

function New-ZxmZipWsl {
    param(
        [Parameter(Mandatory)][string]$SourceDir,
        [Parameter(Mandatory)][string]$ZipPath,
        [string[]]$Exclude = @(),
        [string[]]$Executable = @(),
        [switch]$TopLevelOnly
    )
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    $py = Join-Path $script:WorkRoot 'tmp\zxmzip.py'
    [IO.File]::WriteAllText($py, $script:ZipWslPy, (New-Object System.Text.UTF8Encoding($false)))
    $tag = [IO.Path]::GetFileNameWithoutExtension($ZipPath) -replace '[^A-Za-z0-9._-]', '_'
    $verify = "/tmp/zxm-zip-verify/$tag"
    $exJson = ConvertTo-Json -InputObject @($Exclude) -Compress
    $exeJson = ConvertTo-Json -InputObject @($Executable) -Compress
    $tl = if ($TopLevelOnly) { 1 } else { 0 }
    $cmd = "rm -rf '$verify'; python3 '$(To-WslPath $py)' '$(To-WslPath $SourceDir)' '$(To-WslPath $ZipPath)' '$exJson' '$exeJson' $tl '$verify'"
    $out = & wsl -d (Get-WslDistro) -- bash -lc $cmd 2>&1
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw ("WSL 出 zip 失败（exit=$code）：" + (($out | Select-Object -Last 8) -join ' '))
    }
    $zipLine = $out | Where-Object { $_ -like 'ZIP *' } | Select-Object -Last 1
    $modes = @($out | Where-Object { $_ -like 'MODE *' })
    if (-not $zipLine) { throw "WSL 出 zip 没有回执：$(($out | Out-String).Trim())" }
    $p = @($zipLine -split '\s+')
    $zipItem = Get-Item $ZipPath
    # 可执行位自证：解包后 stat 出来的模式必须全是 755
    $bad = @($modes | Where-Object { $_ -notlike 'MODE 755 *' })
    if ($modes.Count -eq 0) { throw "$([IO.Path]::GetFileName($ZipPath)) 没有可执行位校验回执" }
    return [pscustomobject]@{
        File = $zipItem; Bytes = [int64]$p[1]; Entries = [int]$p[2]
        Modes = $modes; BadModes = $bad
    }
}

function New-ZxmZip {
    param(
        [Parameter(Mandatory)][string]$SourceDir,
        [Parameter(Mandatory)][string]$ZipPath,
        [string[]]$Exclude = @(),
        [string[]]$Executable = @(),
        [switch]$UnixModes,
        [switch]$TopLevelOnly
    )
    Add-Type -AssemblyName System.IO.Compression | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem | Out-Null
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    $base = (Resolve-Path $SourceDir).Path.TrimEnd('\', '/')
    $files = if ($TopLevelOnly) { @(Get-ChildItem $base -File | Sort-Object FullName) }
             else { @(Get-ChildItem $base -Recurse -File | Sort-Object FullName) }
    $fs = [IO.File]::Open($ZipPath, [IO.FileMode]::Create)
    try {
        $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create, $false, [Text.Encoding]::UTF8)
        try {
            foreach ($f in $files) {
                $rel = $f.FullName.Substring($base.Length + 1).Replace('\', '/')
                $skip = $false
                foreach ($pat in $Exclude) { if ($rel -like $pat) { $skip = $true; break } }
                if ($skip) { continue }
                $entry = $zip.CreateEntry($rel, [System.IO.Compression.CompressionLevel]::Optimal)
                if ($UnixModes) {
                    $perm = if ($Executable -contains $rel) { 0x81ED } else { 0x81A4 }   # 0755 / 0644
                    $raw = [uint32]([uint64]$perm -shl 16)
                    $entry.ExternalAttributes = [BitConverter]::ToInt32([BitConverter]::GetBytes($raw), 0)
                }
                $in = [IO.File]::OpenRead($f.FullName)
                $es = $entry.Open()
                try { $in.CopyTo($es) } finally { $es.Dispose(); $in.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $fs.Dispose() }
    return (Get-Item $ZipPath)
}

function Get-ZipEntryCount([string]$zipPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem | Out-Null
    $z = [IO.Compression.ZipFile]::OpenRead($zipPath)
    try { return $z.Entries.Count } finally { $z.Dispose() }
}

# ---------------- 更新日志与构建指纹 ----------------
# 客户端「更新日志」页读程序根目录 UpdateLog.MD；MSI 的说明页也用它
function Get-ChangelogSection([string]$ver) {
    $cl = Join-Path $script:RepoRoot 'CHANGELOG.md'
    if (-not (Test-Path $cl)) { throw "找不到 CHANGELOG.md：$cl" }
    $lines = [IO.File]::ReadAllLines($cl, [Text.Encoding]::UTF8)
    $start = -1; $buf = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match "^## \[$([regex]::Escape($ver))\]") { $start = $i; continue }
        if ($start -ge 0) {
            if ($lines[$i] -match '^## \[') { break }
            $buf += $lines[$i]
        }
    }
    if ($start -lt 0) { throw "CHANGELOG.md 里没有 [$ver] 段，先补上再打包（客户端 UpdateLog.MD 和 MSI 都要它）" }
    return ($lines[$start] + "`r`n" + ($buf -join "`r`n")).Trim()
}

# 源码指纹：项目目录 + Shared 的源码与构建配置的路径与时间戳，用来标记产物出自哪版源码
function Get-SourceFingerprint([string]$projectPath) {
    $dirs = @((Split-Path $projectPath -Parent), (Join-Path $script:RepoRoot 'ZincXManagerShared')) | Select-Object -Unique
    $sb = [Text.StringBuilder]::new()
    foreach ($d in $dirs) {
        if (-not (Test-Path $d)) { continue }
        Get-ChildItem $d -Recurse -File -Include *.cs, *.csproj, *.axaml, *.json, *.resx -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } | Sort-Object FullName |
            ForEach-Object { [void]$sb.Append($_.FullName).Append(':').Append($_.LastWriteTimeUtc.Ticks).Append(';') }
    }
    foreach ($f in 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json', 'NuGet.config') {
        $fp = Join-Path $script:RepoRoot $f
        if (Test-Path $fp) { [void]$sb.Append($fp).Append(':').Append((Get-Item $fp).LastWriteTimeUtc.Ticks).Append(';') }
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($sb.ToString()))) -replace '-', '').ToLower() }
    finally { $sha.Dispose() }
}

function Write-BuildStamp {
    param([string]$Dir, [string]$ProjectPath)
    if (-not (Test-Path $Dir)) { return }
    $hash = Get-SourceFingerprint $ProjectPath
    [IO.File]::WriteAllText((Join-Path $Dir '.buildhash'), ($hash + "`r`n"), (New-Object System.Text.UTF8Encoding($false)))
}

# ---------------- 结果 ----------------
function Add-Result {
    param($Product, $Rid, $File, $Bytes, $Entries, $Status, $Note)
    $script:Results.Add([pscustomobject]@{
        Product = $Product; Rid = $Rid; File = $File
        Bytes = $Bytes; Entries = $Entries; Status = $Status; Note = $Note
    }) | Out-Null
}

function Write-ResultsTable {
    param([string]$Title = '打包结果')
    Write-Host ""
    Write-Host "==== $Title ====" -ForegroundColor White
    $fmt = "{0,-8} {1,-10} {2,-46} {3,12} {4,6}  {5}"
    Write-Host ($fmt -f '产品', 'RID', '文件', '字节', '条目', '状态') -ForegroundColor DarkGray
    foreach ($r in $script:Results) {
        $line = $fmt -f $r.Product, $r.Rid, $r.File, $r.Bytes, $r.Entries, $r.Status
        if ($r.Status -eq '成功') { Write-Host $line -ForegroundColor Green }
        elseif ($r.Status -eq '失败') { Write-Host $line -ForegroundColor Red; if ($r.Note) { Write-Host ("          -> " + $r.Note) -ForegroundColor DarkRed } }
        else { Write-Host $line -ForegroundColor Yellow; if ($r.Note) { Write-Host ("          -> " + $r.Note) -ForegroundColor DarkYellow } }
    }
    $fail = @($script:Results | Where-Object Status -eq '失败').Count
    $okc  = @($script:Results | Where-Object Status -eq '成功').Count
    Write-Host ""
    Write-Host ("合计 成功 $okc / 失败 $fail / 共 $($script:Results.Count)") -ForegroundColor $(if ($fail) { 'Yellow' } else { 'Green' })
}

function Write-Sha256File {
    param([string]$Dir, [string]$Name = 'SHA256.txt')
    $lines = foreach ($f in (Get-ChildItem $Dir -File | Where-Object { $_.Extension -in @('.zip', '.msi', '.jar') } | Sort-Object Name)) {
        $h = (Get-FileHash $f.FullName -Algorithm SHA256).Hash.ToLower()
        "$h  $($f.Name)"
    }
    if (-not $lines) { return }
    $path = Join-Path $Dir $Name
    [IO.File]::WriteAllText($path, (($lines -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding($false)))
    Ok "SHA256.txt 写入 $($lines.Count) 条"
}
