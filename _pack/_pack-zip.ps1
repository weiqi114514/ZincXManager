#Requires -Version 7.0
<#
ZXM ZIP 打包：ZXMS / ZXMC / ZXMOS / ZXMTL / CHAT 五条产品，按 RID 出 zip。
产物落 _pack\out\<版本>\，同时镜像一份解包目录到 _pack\Fastout\（桌面「产物」样式）。

示例：
  pwsh -File _pack-zip.ps1                      # 全部 RID
  pwsh -File _pack-zip.ps1 -Rid win-x64         # 只打 win-x64
  pwsh -File _pack-zip.ps1 -Rid win-x64 -Only ZXMS,ZXMC
#>
param(
    [string]$Version,
    [Alias('Rid')]
    [string[]]$Rids = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64'),
    [string[]]$Only = @(),
    [switch]$SkipFastout,
    [switch]$ReusePublish,
    [switch]$AllowNoAotFallback,
    [switch]$NoSign,
    [switch]$AllowVersionDrift,
    [int]$WaitMinutes = 10,
    [string]$OutRoot,      # 产物目录，默认 <脚本目录>\out
    [string]$FastRoot,     # 解包镜像目录，默认 <脚本目录>\Fastout
    [string]$WorkRoot,     # 中间物目录，默认 <脚本目录>\.work
    [string]$RcodesignPath = '/home/exit/codesign/apple-codesign-0.29.0-x86_64-unknown-linux-musl/rcodesign'
)

. (Join-Path $PSScriptRoot '_pack-common.ps1')
if ($OutRoot -or $FastRoot -or $WorkRoot) { Set-PackRoots -OutRoot $OutRoot -FastRoot $FastRoot -WorkRoot $WorkRoot }

$ALL_RIDS = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')

$PRODUCTS = @(
    [pscustomobject]@{ Name = 'ZXMOS'; Fast = '1-官方服务端 ZXMOS'; Rids = $ALL_RIDS
        Proj  = (Join-Path $script:OfficialRoot 'ZincXManagerOServer\ZincXManagerOServer.csproj')
        Props = @{ PublishAot = 'true' } }
    [pscustomobject]@{ Name = 'ZXMS';  Fast = '2-子服务端 ZXMS'; Rids = $ALL_RIDS
        Proj  = (Join-Path $script:RepoRoot 'ZincXManagerServer\ZincXManagerServer.csproj')
        Props = @{ PublishAot = 'false'; PublishSingleFile = 'true' } }
    [pscustomobject]@{ Name = 'ZXMC';  Fast = '3-客户端 ZXMC'; Rids = $ALL_RIDS
        Proj  = (Join-Path $script:RepoRoot 'ZincXManagerClient\ZincXManagerClient.csproj')
        Props = @{ PublishAot = 'true' } }
    [pscustomobject]@{ Name = 'ZXMTL'; Fast = '4-许可证工具 ZXMTL'; Rids = $ALL_RIDS
        Proj  = (Join-Path $script:OfficialRoot 'ZincXManagerLicTool\ZincXManagerLicTool.csproj')
        Props = @{ PublishAot = 'true' } }
    [pscustomobject]@{ Name = 'Tests'; Fast = '5-全量测试 ZincXManagerTests'; Rids = @('win-x64')
        Proj  = (Join-Path $script:RepoRoot 'tests\ZincXManagerTests\ZincXManagerTests.csproj')
        Props = @{ PublishAot = 'false' } }
)

# CHAT 只有单文件 exe 一种形态，只为 win-x64 出，编译进 ZXMS 目录（与旧流程一致）
$CHAT = [pscustomobject]@{
    Name = 'CHAT'; Proj = (Join-Path $script:RepoRoot 'ZincXManagerChat\ZincXManagerChat.csproj')
    Props = @{ PublishAot = 'false'; PublishSingleFile = 'true'; IncludeNativeLibrariesForSelfExtract = 'true' }
}

# ---------------- 产品后处理 ----------------
function Remove-PackJunk([string]$dir) {
    # *.dbg 是 Linux AOT 的调试符号，单个 70 MB+，绝不能进包
    Get-ChildItem $dir -Recurse -File -Include *.pdb, *.log, *.dbg | Remove-Item -Force -ErrorAction SilentlyContinue
    Get-ChildItem $dir -Recurse -File -Include *.bak, *.bak-* | Remove-Item -Force -ErrorAction SilentlyContinue
}

function Add-ZxmsRuntimeLib {
    param([string]$Rid, [string]$Tag, [string]$PublishDir)
    $dlls = New-ZxmsLibSet -Rid $Rid -Tag $Tag
    $lib = Join-Path $PublishDir 'lib'
    if (Test-Path $lib) { Remove-Item $lib -Recurse -Force }
    New-Item -ItemType Directory -Path $lib -Force | Out-Null
    foreach ($d in $dlls) { Copy-Item $d.FullName (Join-Path $lib $d.Name) -Force }
    Ok "引用集 $($dlls.Count) 个 dll -> lib\"
}

# macOS 客户端落成 .app（与桌面「产物」一致）；只组装，签名由 Invoke-MacAdhocSign 负责
function New-MacBundle {
    param([string]$PublishDir, [string]$WorkDir, [string]$Version)

    if (Test-Path $WorkDir) { Remove-Item $WorkDir -Recurse -Force }
    $bundle = Join-Path $WorkDir 'ZincXManager.app'
    $contents = Join-Path $bundle 'Contents'
    $macos = Join-Path $contents 'MacOS'
    New-Item -ItemType Directory -Path $macos -Force | Out-Null
    Get-ChildItem $PublishDir -Force | ForEach-Object { Copy-Item $_.FullName $macos -Recurse -Force }

    $short = ($Version -replace '^[a-z]+', '') -replace '[a-z]$', ''
    $plist = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key><string>zh_CN</string>
    <key>CFBundleDisplayName</key><string>ZincXManager 客户端</string>
    <key>CFBundleExecutable</key><string>ZincXManagerClient</string>
    <key>CFBundleIdentifier</key><string>top.zincms.zxmc</string>
    <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
    <key>CFBundleName</key><string>ZincXManager</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>$short</string>
    <key>CFBundleVersion</key><string>$short</string>
    <key>LSMinimumSystemVersion</key><string>11.0</string>
    <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
"@
    [IO.File]::WriteAllText((Join-Path $contents 'Info.plist'), $plist, (New-Object System.Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText((Join-Path $contents 'PkgInfo'), 'APPL????', (New-Object System.Text.UTF8Encoding($false)))
    return $bundle
}

# ---------------- macOS Ad-hoc 签名 ----------------
# 任何一步失败都抛错，不降级为 Warn；签名与自检都在 WSL 原生盘上的副本做，通过后才回拷。
$script:MachOScanPy = @'
import os, sys, struct, json

THIN = (0xFEEDFACE, 0xFEEDFACF, 0xCEFAEDFE, 0xCFFAEDFE)
FAT_BIG = (0xCAFEBABE, 0xCAFEBABF)
FAT_LITTLE = (0xBEBAFECA, 0xBFBAFECA)


def macho_slices(full):
    if os.path.islink(full) or not os.path.isfile(full):
        return None
    try:
        size = os.path.getsize(full)
        if size < 4:
            return None
        with open(full, 'rb') as f:
            head = f.read(8)
            magic = struct.unpack('>I', head[:4])[0]
            if magic in THIN:
                return magic, 1
            if magic not in FAT_BIG and magic not in FAT_LITTLE:
                return None
            if len(head) < 8:
                return None
            endian = '>' if magic in FAT_BIG else '<'
            count = struct.unpack(endian + 'I', head[4:8])[0]
            if count < 1 or count > 64:
                return None
            is64 = magic in (0xCAFEBABF, 0xBFBAFECA)
            entry_size = 32 if is64 else 20
            header_size = 8 + count * entry_size
            if size < header_size:
                return None
            for i in range(count):
                f.seek(8 + i * entry_size)
                raw = f.read(entry_size)
                if is64:
                    _, _, offset, length, _, _ = struct.unpack(endian + 'IIQQII', raw)
                else:
                    _, _, offset, length, _ = struct.unpack(endian + 'IIIII', raw)
                if length <= 0 or offset < header_size or offset + length > size:
                    return None
                f.seek(offset)
                slice_magic = struct.unpack('>I', f.read(4))[0]
                if slice_magic not in THIN:
                    return None
            return magic, count
    except (OSError, struct.error):
        return None


def main():
    root = sys.argv[1]
    found = []
    if os.path.islink(root):
        pass
    elif os.path.isfile(root):
        r = macho_slices(root)
        if r:
            found.append({'path': '.', 'slices': r[1], 'magic': '%08x' % r[0]})
    elif os.path.isdir(root):
        for dirpath, dirnames, filenames in os.walk(root):
            dirnames[:] = sorted(d for d in dirnames if not os.path.islink(os.path.join(dirpath, d)))
            for name in sorted(filenames):
                full = os.path.join(dirpath, name)
                if os.path.islink(full):
                    continue
                r = macho_slices(full)
                if r:
                    rel = os.path.relpath(full, root).replace(os.sep, '/')
                    found.append({'path': rel, 'slices': r[1], 'magic': '%08x' % r[0]})
    else:
        sys.stderr.write('not found: %s\n' % root)
        sys.exit(2)
    print(json.dumps(found))


main()
'@

# wsl.exe -d <distro> -- <FilePath> <Arguments...>，不经过 shell，参数原样传递
function Invoke-WslCapture {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @()
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = 'wsl.exe'
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $psi.CreateNoWindow = $true
    $psi.ArgumentList.Add('-d')
    $psi.ArgumentList.Add((Get-WslDistro))
    $psi.ArgumentList.Add('--')
    $psi.ArgumentList.Add($FilePath)
    foreach ($a in $Arguments) { $psi.ArgumentList.Add([string]$a) }
    $p = [System.Diagnostics.Process]::Start($psi)
    try {
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        $p.WaitForExit()
        $stdout = $outTask.GetAwaiter().GetResult()
        $stderr = $errTask.GetAwaiter().GetResult()
        $code = $p.ExitCode
    } finally { $p.Dispose() }
    return [pscustomobject]@{ ExitCode = $code; Stdout = $stdout; Stderr = $stderr }
}

function Assert-MacSignTool {
    param([string]$RcodesignPath = $script:RcodesignPath)
    if ($NoSign) { return }
    if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) {
        throw '找不到命令 wsl.exe，无法调用 rcodesign 做 macOS Ad-hoc 签名；确需未签名产物请显式加 -NoSign'
    }
    $distro = Get-WslDistro
    $chk = Invoke-WslCapture -FilePath 'test' -Arguments @('-x', $RcodesignPath)
    if ($chk.ExitCode -ne 0) {
        throw "WSL($distro) 里找不到可执行的 rcodesign：$RcodesignPath（test -x exit=$($chk.ExitCode)）"
    }
    $ver = Invoke-WslCapture -FilePath $RcodesignPath -Arguments @('--version')
    if ($ver.ExitCode -ne 0) {
        $detail = (($ver.Stdout + "`n" + $ver.Stderr).Trim() -split "`n" | Select-Object -Last 5) -join ' '
        throw "rcodesign --version 失败：$RcodesignPath（exit=$($ver.ExitCode)）：$detail"
    }
    $v = ($ver.Stdout.Trim() -split "`n" | Select-Object -First 1)
    Ok "macOS 签名工具就绪：$v（$RcodesignPath）"
}

function Invoke-WslRcodesign {
    param(
        [Parameter(Mandatory)][string]$RcodesignPath,
        [Parameter(Mandatory)][string[]]$Arguments
    )
    $r = Invoke-WslCapture -FilePath $RcodesignPath -Arguments $Arguments
    $text = ($r.Stdout + "`n" + $r.Stderr).Trim()
    if ($r.ExitCode -ne 0) {
        $tail = (($text -split "`n") | Select-Object -Last 12) -join "`n"
        throw "rcodesign $($Arguments -join ' ') 失败（exit=$($r.ExitCode)）：$tail"
    }
    return [pscustomobject]@{ ExitCode = $r.ExitCode; Stdout = $r.Stdout; Stderr = $r.Stderr; Text = $text }
}

function Get-MacMachOList {
    param([Parameter(Mandatory)][string]$Path)
    $isWsl = $Path.StartsWith('/')
    if ($isWsl) {
        $wslRoot = $Path.TrimEnd('/')
        $winRoot = $null
    } else {
        if (-not (Test-Path -LiteralPath $Path)) { throw "路径不存在：$Path" }
        $winRoot = (Resolve-Path -LiteralPath $Path).Path
        $wslRoot = To-WslPath $winRoot
    }
    $pyWin = Join-Path $script:WorkRoot 'tmp\zxm-macho-scan.py'
    $pyDir = Split-Path $pyWin -Parent
    if (-not (Test-Path -LiteralPath $pyDir)) { New-Item -ItemType Directory -Path $pyDir -Force | Out-Null }
    [IO.File]::WriteAllText($pyWin, $script:MachOScanPy, (New-Object System.Text.UTF8Encoding($false)))
    $r = Invoke-WslCapture -FilePath 'python3' -Arguments @((To-WslPath $pyWin), $wslRoot)
    if ($r.ExitCode -ne 0) {
        throw "扫描 Mach-O 失败（exit=$($r.ExitCode)）：$((($r.Stderr + ' ' + $r.Stdout).Trim()))"
    }
    $json = $r.Stdout.Trim()
    if (-not $json) { throw "扫描 Mach-O 没有输出：$Path" }
    $items = @($json | ConvertFrom-Json)
    $out = foreach ($it in $items) {
        $rel = [string]$it.path
        $full = if ($rel -eq '.') { if ($isWsl) { $wslRoot } else { $winRoot } } else { if ($isWsl) { "$wslRoot/$rel" } else { Join-Path $winRoot ($rel -replace '/', '\') } }
        [pscustomobject]@{
            RelativePath = $rel
            Slices       = [int]$it.slices
            Magic        = [string]$it.magic
            WslPath      = if ($isWsl) { $full } else { To-WslPath $full }
            WindowsPath  = if ($isWsl) { $null } else { $full }
        }
    }
    return @($out)
}

function Test-MacAdhocSignature {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][ValidateSet('Bundle', 'Binary')][string]$Kind,
        [string]$RcodesignPath = $script:RcodesignPath
    )
    $isWsl = $Path.StartsWith('/')
    if ($Kind -eq 'Bundle') {
        if ($isWsl) {
            $cr = "$($Path.TrimEnd('/'))/Contents/_CodeSignature/CodeResources"
            $chk = Invoke-WslCapture -FilePath 'test' -Arguments @('-s', $cr)
            if ($chk.ExitCode -ne 0) { throw "bundle 缺少签名文件或为空：Contents/_CodeSignature/CodeResources（$Path）" }
        } else {
            $cr = Join-Path $Path 'Contents\_CodeSignature\CodeResources'
            if (-not (Test-Path -LiteralPath $cr)) { throw "bundle 缺少签名文件：Contents/_CodeSignature/CodeResources（$Path）" }
            if ((Get-Item -LiteralPath $cr).Length -le 0) { throw "bundle 的 CodeResources 为空（$Path）" }
        }
    }
    $list = @(Get-MacMachOList -Path $Path)
    if ($list.Count -eq 0) { throw "没有找到 Mach-O 文件：$Path" }
    foreach ($m in $list) {
        $sig = Invoke-WslRcodesign -RcodesignPath $RcodesignPath -Arguments @('print-signature-info', $m.WslPath)
        $text = $sig.Text
        if ($text -cmatch 'CMS error|Error:') {
            $hit = ($text -split "`n" | Where-Object { $_ -cmatch 'CMS error|Error:' } | Select-Object -First 1)
            throw "签名校验失败：$($m.RelativePath) 输出含错误：$($hit.Trim())"
        }
        $hits = ([regex]::Matches($text, [regex]::Escape('CodeSignatureFlags(ADHOC)'))).Count
        if ($hits -ne $m.Slices) {
            throw "签名校验失败：$($m.RelativePath) 有 $($m.Slices) 个切片，ADHOC 标记出现 $hits 次"
        }
    }
    return $list
}

function Invoke-MacAdhocSign {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][ValidateSet('Bundle', 'Binary')][string]$Kind,
        [string]$RcodesignPath = $script:RcodesignPath
    )
    if ($Path.StartsWith('/')) { throw "Invoke-MacAdhocSign 只接受 Windows 路径：$Path" }
    if (-not (Test-Path -LiteralPath $Path)) { throw "签名目标不存在：$Path" }
    $winPath = (Resolve-Path -LiteralPath $Path).Path
    $wslSrc = To-WslPath $winPath
    $leaf = Split-Path $winPath -Leaf

    $srcList = @(Get-MacMachOList -Path $winPath)
    if ($Kind -eq 'Bundle') {
        $required = @('Contents/MacOS/ZincXManagerClient', 'Contents/MacOS/libAvaloniaNative.dylib', 'Contents/MacOS/libHarfBuzzSharp.dylib', 'Contents/MacOS/libSkiaSharp.dylib')
        $have = @($srcList | ForEach-Object { $_.RelativePath })
        foreach ($req in $required) {
            if ($have -notcontains $req) { throw "bundle 缺少必需的 Mach-O：$req（$winPath）" }
        }
    } elseif ($srcList.Count -eq 0) {
        throw "不是 Mach-O 文件：$winPath"
    }

    # /mnt 是 drvfs，chmod 无效；必须在 WSL 原生盘上签名
    $stage = "/tmp/zxm-sign-$([guid]::NewGuid().ToString('N'))"
    $staged = "$stage/$leaf"
    try {
        $mk = Invoke-WslCapture -FilePath 'mkdir' -Arguments @('-p', $stage)
        if ($mk.ExitCode -ne 0) { throw "创建 WSL 临时目录失败（$stage）：$($mk.Stderr.Trim())" }
        $cp = Invoke-WslCapture -FilePath 'cp' -Arguments @('-a', $wslSrc, $staged)
        if ($cp.ExitCode -ne 0) { throw "复制签名副本失败（$wslSrc -> $staged）：$($cp.Stderr.Trim())" }
        $ch = Invoke-WslCapture -FilePath 'chmod' -Arguments @('-R', 'u+rwX', $staged)
        if ($ch.ExitCode -ne 0) { throw "chmod 签名副本失败（$staged）：$($ch.Stderr.Trim())" }

        Invoke-WslRcodesign -RcodesignPath $RcodesignPath -Arguments @('sign', $staged) | Out-Null
        Test-MacAdhocSignature -Path $staged -Kind $Kind -RcodesignPath $RcodesignPath | Out-Null

        if ($Kind -eq 'Bundle') { Remove-Item -LiteralPath $winPath -Recurse -Force }
        $back = Invoke-WslCapture -FilePath 'cp' -Arguments @('-a', $staged, $wslSrc)
        if ($back.ExitCode -ne 0) { throw "签名结果回拷失败（$staged -> $wslSrc）：$($back.Stderr.Trim())" }
        if (-not (Test-Path -LiteralPath $winPath)) { throw "签名结果回拷后目标不存在：$winPath" }

        if ($Kind -eq 'Binary') {
            $sum = Invoke-WslCapture -FilePath 'sha256sum' -Arguments @($staged, $wslSrc)
            if ($sum.ExitCode -ne 0) { throw "回拷后计算 SHA256 失败：$((($sum.Stderr + ' ' + $sum.Stdout).Trim()))" }
            $hashes = @($sum.Stdout -split "`n" | Where-Object { $_.Trim() } | ForEach-Object { ($_ -split '\s+')[0].ToLower() })
            if ($hashes.Count -lt 2) { throw "回拷后 SHA256 输出不完整：$($sum.Stdout.Trim())" }
            if ($hashes[0] -ne $hashes[1]) { throw "回拷后 SHA256 不一致（临时 $($hashes[0]) / 落盘 $($hashes[1])）：$winPath" }
        }

        Test-MacAdhocSignature -Path $winPath -Kind $Kind -RcodesignPath $RcodesignPath | Out-Null
        Ok "macOS Ad-hoc 签名完成：$winPath"
        return $winPath
    } finally {
        try {
            $rm = Invoke-WslCapture -FilePath 'rm' -Arguments @('-rf', $stage)
            if ($rm.ExitCode -ne 0) { Warn "清理 WSL 签名临时目录失败（exit=$($rm.ExitCode)）：$stage" }
        } catch { Warn "清理 WSL 签名临时目录失败：$stage" }
    }
}

# ---------------- Fastout 镜像 ----------------
function Copy-Fastout {
    param([string]$Product, [string]$FastName, [string]$Rid, [string]$SrcDir, $Version, [switch]$TopLevelOnly)

    if ($SkipFastout) { return }
    # Fastout 每个平台只留一份解包镜像：固定取 x64（amd64），arm64 只出 zip，不覆盖同一平台目录
    if ($Rid -like '*-arm64') { return }
    $plat = Get-PlatformDir $Rid
    $dest = Join-Path (Join-Path $script:FastRoot $FastName) $plat
    if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
    New-Item -ItemType Directory -Path $dest -Force | Out-Null

    switch ($Product) {
        'ZXMC' {
            if ($plat -eq 'macOS') {
                # mac 侧 SrcDir 是 .app 的父目录，整包放出去，解压即可拖进「应用程序」
                $app = Join-Path $SrcDir 'ZincXManager.app'
                if (Test-Path $app) { Copy-Item $app $dest -Recurse -Force }
                break
            }
            $exe = if ($plat -eq 'win') { 'ZincXManagerClient.exe' } else { 'ZincXManagerClient' }
            Get-ChildItem $SrcDir -Force | Where-Object {
                $_.Name -eq $exe -or $_.Name -eq 'UpdateLog.MD' -or
                $_.Name -like 'lib*.dll' -or $_.Name -like 'lib*.so' -or $_.Name -like 'lib*.dylib' -or
                $_.Name -like 'av_libglesv2.*'
            } | ForEach-Object { Copy-Item $_.FullName $dest -Recurse -Force }
        }
        default {
            $items = if ($TopLevelOnly) { Get-ChildItem $SrcDir -File -Force } else { Get-ChildItem $SrcDir -Force }
            $items | Where-Object { $_.Name -notlike '*.pdb' } |
                ForEach-Object { Copy-Item $_.FullName $dest -Recurse -Force }
        }
    }
}

# ---------------- 主流程 ----------------
Step '前置检查'
Assert-Toolchain
Assert-DotnetIdle -WaitMinutes $WaitMinutes
$ver = Resolve-ZxmVersion -Override $Version
Info "版本 $($ver.Version)（数值 $($ver.Numeric)）"
foreach ($kv in $ver.Seen.GetEnumerator()) { Info ("  {0,-6} {1}" -f $kv.Key, $kv.Value) }
if ($ver.Drift.Count -gt 0) {
    $msg = '版本号不一致：' + ($ver.Drift -join '，')
    if (-not $AllowVersionDrift) { throw $msg + '；先统一或加 -AllowVersionDrift' }
    Warn $msg
}
if ($NoSign) { Warn '显式 -NoSign，本次产物未做脚本签名' }
Assert-MacSignTool

$verOut = Join-Path $script:OutRoot $ver.Version
if (-not (Test-Path $verOut)) { New-Item -ItemType Directory -Path $verOut -Force | Out-Null }
Info "产物目录 $verOut"

$todo = $PRODUCTS
if ($Only.Count -gt 0) { $todo = @($PRODUCTS | Where-Object { $Only -contains $_.Name }) }
if ($todo.Count -eq 0) { throw "没有匹配的产品：$($Only -join ',')" }

$total = [Diagnostics.Stopwatch]::StartNew()

# Fastout 只存最新：全量跑时先把要重建的产品目录整个清掉，免得上轮停用的平台残留
$fullRun = ($Rids.Count -eq $ALL_RIDS.Count) -and ($Only.Count -eq 0)
if (-not $SkipFastout -and $fullRun) {
    foreach ($p in $todo) {
        $d = Join-Path $script:FastRoot $p.Fast
        if (Test-Path $d) { Remove-Item $d -Recurse -Force }
    }
    Ok "Fastout 清空重建：$((($todo | ForEach-Object Fast) -join '、'))"
}

foreach ($rid in $Rids) {
    if ($ALL_RIDS -notcontains $rid) { throw "不支持的 RID：$rid（可用：$($ALL_RIDS -join ', ')）" }
    $plat = Get-PlatformDir $rid
    Step "[$rid] 开始"

    foreach ($p in $todo) {
        $name = $p.Name
        $zipName = Get-BundleName $name $ver.Version $rid
        $zipPath = Join-Path $verOut $zipName

        if ($p.Rids -notcontains $rid) {
            Add-Result $name $rid $zipName 0 0 '未做' "该产品只出 $($p.Rids -join ',')"
            continue
        }
        if (-not (Test-Path $p.Proj)) {
            Add-Result $name $rid $zipName 0 0 '失败' "项目文件不存在：$($p.Proj)"
            continue
        }

        if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $pubDir = Join-Path $script:WorkRoot "publish\$name-$rid"
        try {
            Info "[$name] publish -> $rid"
            $props = @{}
            foreach ($k in $p.Props.Keys) { $props[$k] = $p.Props[$k] }
            # AOT 只能用同构工具链：arm64 没有 MSVC 交叉链接器，macOS 与 linux 都不能在 Windows 上编原生码，
            # 这几档退回单文件自包含（功能一致，体积大）；linux-x64 进 WSL 里真 AOT。
            $useWsl = $false
            if ($rid -like '*-arm64' -or $plat -eq 'macOS') {
                if ($props['PublishAot'] -eq 'true') {
                    $props['PublishAot'] = 'false'
                    $props['PublishSingleFile'] = 'true'
                }
            } elseif ($rid -eq 'linux-x64' -and $props['PublishAot'] -eq 'true') {
                $useWsl = $true
            }
            $fd = ($name -eq 'Tests')
            $degraded = $false
            if ($ReusePublish -and (Test-Path $pubDir) -and @(Get-ChildItem $pubDir -File).Count -gt 0) {
                Ok '复用已有发布物'
            } else {
            $r = if ($useWsl) {
                Invoke-ZxmPublishWsl -Project $p.Proj -Rid $rid -OutDir $pubDir -Props $props -Label "$name-$rid-wsl"
            } else {
                Invoke-ZxmPublish -Project $p.Proj -Rid $rid -OutDir $pubDir -Props $props -FrameworkDependent:$fd -Label "$name-$rid"
            }
            # AOT 失败（arm64 runtime pack restore 不通、缺链接器等）退回单文件自包含，状态记「降级」
            if (-not $r.Ok -and $AllowNoAotFallback -and $props['PublishAot'] -eq 'true') {
                Warn "[$name] AOT 失败，退回单文件自包含"
                $props['PublishAot'] = 'false'
                $props['PublishSingleFile'] = 'true'
                $r = Invoke-ZxmPublish -Project $p.Proj -Rid $rid -OutDir $pubDir -Props $props -FrameworkDependent:$fd -Label "$name-$rid-noaot"
                if ($r.Ok) { $degraded = $true }
            }
            if (-not $r.Ok) { Add-Result $name $rid $zipName 0 0 '失败' ("publish exit=$($r.Code)：" + ($r.Tail -split "`n" | Select-Object -Last 1)); continue }

            # CHAT 并进 ZXMS（单文件 exe 落在同一目录）
            if ($name -eq 'ZXMS' -and $rid -eq 'win-x64') {
                $chatTmp = Join-Path $script:WorkRoot 'publish\_CHAT-tmp'
                $cr = Invoke-ZxmPublish -Project $CHAT.Proj -Rid $rid -OutDir $chatTmp -Props $CHAT.Props -Label "CHAT-$rid"
                if ($cr.Ok) {
                    Get-ChildItem $chatTmp -File | ForEach-Object { Copy-Item $_.FullName $pubDir -Force }
                    Ok '聊天宿主 ZincXManagerChat.exe 并入 ZXMS'
                } else {
                    Warn "聊天宿主打包失败：$($cr.Tail -split "`n" | Select-Object -Last 1)"
                }
            }
            }

            Remove-PackJunk $pubDir
            Write-BuildStamp -Dir $pubDir -ProjectPath $p.Proj
            if ($name -eq 'ZXMC') {
                $ul = Get-ChangelogSection $ver.Version
                [IO.File]::WriteAllText((Join-Path $pubDir 'UpdateLog.MD'), $ul, (New-Object System.Text.UTF8Encoding($false)))
                Ok "UpdateLog.MD $($ul.Length) 字符"
            }

            if ($name -eq 'ZXMS') {
                if (-not (Test-Path (Join-Path $pubDir 'lib'))) {
                    Add-ZxmsRuntimeLib -Rid $rid -Tag "$name-$rid" -PublishDir $pubDir
                }
                Get-ChildItem $pubDir -File -Filter '*.xml' | Remove-Item -Force -ErrorAction SilentlyContinue
            }

            # zip 的根：mac 的 .app 目录本身必须进包（解压出来才是能拖进「应用程序」的包）
            $srcDir = $pubDir
            $zipSrc = $pubDir
            if ($name -eq 'ZXMC' -and $plat -eq 'macOS') {
                $bundle = New-MacBundle -PublishDir $pubDir -WorkDir (Join-Path $script:WorkRoot "macbundle\$rid") -Version $ver.Version
                $srcDir = $bundle
                $zipSrc = Split-Path $bundle -Parent
            }

            $exe = switch ($name) {
                'ZXMC'  { if ($plat -eq 'win') { 'ZincXManagerClient.exe' } else { 'ZincXManagerClient' } }
                'ZXMS'  { if ($plat -eq 'win') { 'ZincXManagerServer.exe' } else { 'ZincXManagerServer' } }
                'ZXMOS' { if ($plat -eq 'win') { 'ZincXManagerOServer.exe' } else { 'ZincXManagerOServer' } }
                'ZXMTL' { if ($plat -eq 'win') { 'ZincXManagerLicTool.exe' } else { 'ZincXManagerLicTool' } }
                'Tests' { 'ZincXManagerTests.exe' }
            }
            if ($plat -eq 'macOS' -and -not $NoSign) {
                if ($name -eq 'ZXMC') {
                    Invoke-MacAdhocSign -Path $bundle -Kind Bundle | Out-Null
                } else {
                    $mainExe = Join-Path $pubDir $exe
                    Invoke-MacAdhocSign -Path $mainExe -Kind Binary | Out-Null
                    foreach ($m in @(Get-MacMachOList -Path $pubDir)) {
                        if ($m.WindowsPath -and $m.WindowsPath -ne $mainExe) {
                            Invoke-MacAdhocSign -Path $m.WindowsPath -Kind Binary | Out-Null
                        }
                    }
                }
            }
            $exec = @()
            if ($zipSrc -eq $pubDir -and $exe) { $exec += $exe }
            if ($name -eq 'ZXMC' -and $plat -eq 'macOS') { $exec += 'ZincXManager.app/Contents/MacOS/ZincXManagerClient' }

            $exclude = @('*.pdb', '*.log')
            if ($plat -eq 'win') {
                $zf = New-ZxmZip -SourceDir $zipSrc -ZipPath $zipPath -Exclude $exclude -Executable $exec -TopLevelOnly:($name -eq 'Tests')
                $cnt = Get-ZipEntryCount $zipPath
            } else {
                # Linux/macOS 的包在 WSL 里用 python3 写权限位，并解包 stat 自证主程序是 755
                $zf = New-ZxmZipWsl -SourceDir $zipSrc -ZipPath $zipPath -Exclude $exclude -Executable $exec -TopLevelOnly:($name -eq 'Tests')
                if ($zf.BadModes.Count -gt 0) { throw ("可执行位校验不过：" + ($zf.BadModes -join '，')) }
                $cnt = $zf.Entries
                Info ("  解包 stat：" + ($zf.Modes -join ' / '))
            }
            $zipLen = (Get-Item $zipPath).Length
            Copy-Fastout -Product $name -FastName $p.Fast -Rid $rid -SrcDir $zipSrc -Version $ver.Version -TopLevelOnly:($name -eq 'Tests')
            $st = if ($degraded) { '降级' } elseif ($plat -eq 'macOS' -and $NoSign) { '未签名（-NoSign）' } else { '成功' }
            $note = if ($degraded) { "{0:N0}s（非AOT）" -f $sw.Elapsed.TotalSeconds } else { "{0:N0}s" -f $sw.Elapsed.TotalSeconds }
            Add-Result $name $rid $zipName $zipLen $cnt $st $note
            Ok "[$name] $zipName  $([math]::Round($zipLen/1MB,1)) MB / $cnt 条目"
        } catch {
            $msg = $_.Exception.Message -replace "`r?`n", ' '
            $where = ($_.ScriptStackTrace -split "`n" | Select-Object -First 1)
            if ($where) { $msg = "$msg（$($where.Trim())）" }
            if ($msg.Length -gt 220) { $msg = $msg.Substring(0, 220) + '…' }
            if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue }
            Add-Result $name $rid $zipName 0 0 '失败' $msg
            Bad "[$name] $msg"
        }
    }
}

Write-Sha256File -Dir $verOut
Write-ResultsTable -Title "ZIP 打包结果（$($ver.Version)）"
Info ("总耗时 {0:N0}s" -f $total.Elapsed.TotalSeconds)
Info "产物：$verOut"
if (-not $SkipFastout) { Info "解包镜像：$($script:FastRoot)" }
if ($script:Warnings.Count -gt 0) { Write-Host ""; Write-Host "警告 $($script:Warnings.Count) 条：" -ForegroundColor Yellow; $script:Warnings | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow } }

$fail = @($script:Results | Where-Object Status -eq '失败').Count
$left = @(Get-Process dotnet -ErrorAction SilentlyContinue).Count
if ($left -gt 0) { Warn "结束时仍有 $left 个 dotnet 进程（可能是别的程序），未自动结束" }
exit ([int]($fail -gt 0))
