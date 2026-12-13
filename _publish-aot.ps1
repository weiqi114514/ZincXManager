<#
  一键打包: 五个 Windows AOT 产物 + ZXMS/ZXMC 的 Linux AOT + 客户端 MSI/便携 zip
            + macOS 自包含单文件(客户端套 .app) + 刷新桌面目录。

  用法:
    pwsh -File _publish-aot.ps1                    # 按 csproj 里的 InformationalVersion 打包,五个 Windows 产物并行编
    pwsh -File _publish-aot.ps1 -Jobs 3            # 并行度(默认 2,最多 3)
    pwsh -File _publish-aot.ps1 -SkipLinux         # 不出 Linux
    pwsh -File _publish-aot.ps1 -SkipMac           # 不出 macOS
    pwsh -File _publish-aot.ps1 -SkipInstaller     # 不出 MSI/zip/tar.gz,只刷程序目录
    pwsh -File _publish-aot.ps1 -WindowsOnly ZXMC  # 只重编某几个 Windows 产物(逗号分隔)
    pwsh -File _publish-aot.ps1 -Force             # 忽略源码指纹强制重编
    pwsh -File _publish-aot.ps1 -Desktop D:\out    # 交付目录(默认 publish\aot)
    pwsh -File _publish-aot.ps1 -AotPack D:\pack   # 交付包校验目录(默认 ..\_aot\pack)

  产物:
    publish\<名字>-win-x64\            各端 AOT 单文件
    publish\ZXMS-linux-x64\ 等         Linux AOT(在 WSL 里编,AOT 不能交叉编译)
    publish\ZXMC-macOS-arm64\ 等       macOS 自包含单文件(客户端已套 .app)
    <Desktop>\<版本>\1-官方服务端 ZXMOS\ ... 6-模组 ZXMM\   交付目录,按版本号分
    <Desktop>\安装包\*.msi / *.zip / *.tar.gz               安装包,结束后自动归档到 安装包\归档\<版本>\
#>
param(
    [string]$Version = "",
    [string]$Desktop = "",
    [string]$AotPack = "",
    [string]$Rcodesign = "",
    [string]$WslDistro = "Ubuntu",
    [int]$Jobs = 0,
    [string[]]$WindowsOnly = @(),
    [switch]$SkipLinux,
    [switch]$SkipMac,
    [switch]$SkipInstaller,
    [switch]$SkipPackCheck,
    [switch]$Force
)

Set-StrictMode -Off
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# ---------------- 常量(沿用) ----------------
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$parent = Split-Path -Parent $root
$official = Join-Path $parent 'ZincXManager-Official'
$modDir = Join-Path $root 'ZincXManagerMod'
$modDirAlt = Join-Path $parent 'ZincXManagerMod'
if (-not (Test-Path $modDir) -and (Test-Path $modDirAlt)) { $modDir = $modDirAlt }
$out = Join-Path $root 'publish'

# 输出/校验目录默认落在仓库内,不再依赖某台机器上的 G:\ 目录;传了参数就以参数为准
if ([string]::IsNullOrWhiteSpace($Desktop)) { $Desktop = Join-Path $out 'aot' }
if ([string]::IsNullOrWhiteSpace($AotPack)) {
    # 交付包校验根:环境变量优先,其次按仓库相对位置找;都找不到时由校验段 Warn 跳过
    if (-not [string]::IsNullOrWhiteSpace($env:ZXM_AOT_PACK)) {
        $AotPack = $env:ZXM_AOT_PACK
    } else {
        $packCandidates = @(
            (Join-Path $parent '_aot\pack'),
            (Join-Path $root '_aot\pack')
        )
        $AotPack = $packCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
        if (-not $AotPack) { $AotPack = Join-Path $parent '_aot\pack' }
    }
}

# rcodesign(仅 macOS 签名用):按 环境变量 → 仓库 tools → 上级目录 tools 的顺序找;都找不到就跳过签名
if ([string]::IsNullOrWhiteSpace($Rcodesign)) {
    $rcCandidates = @(
        $env:ZXM_RCODESIGN,
        (Join-Path $root 'tools\rcodesign\apple-codesign-0.29.0-x86_64-pc-windows-msvc\rcodesign.exe'),
        (Join-Path $parent 'tools\rcodesign\apple-codesign-0.29.0-x86_64-pc-windows-msvc\rcodesign.exe')
    )
    foreach ($c in $rcCandidates) {
        if ($c -and (Test-Path $c)) { $Rcodesign = $c; break }
    }
}
$rcodesignPath = $Rcodesign
$total = [System.Diagnostics.Stopwatch]::StartNew()
$script:warnings = New-Object System.Collections.Generic.List[string]
$script:generatedPackages = New-Object System.Collections.Generic.List[string]

if ($Jobs -le 0) { $Jobs = 2 }
if ($Jobs -gt 3) { $Jobs = 3 }

# ---------------- 小工具 ----------------
function Step([string]$text) {
    Write-Host ""
    Write-Host ("[{0,5:N1}s] ==> {1}" -f $total.Elapsed.TotalSeconds, $text) -ForegroundColor Cyan
}
function Info([string]$text) { Write-Host "    $text" -ForegroundColor DarkGray }
function Ok([string]$text)   { Write-Host "    $text" -ForegroundColor Green }
function Warn([string]$text) { Write-Host "    $text" -ForegroundColor Yellow; $script:warnings.Add($text) }
function Assert-LastExit([string]$what) {
    if ($LASTEXITCODE -ne 0) { throw "$what 失败(exit=$LASTEXITCODE)" }
}

# Windows 盘符路径转 WSL 路径:E:\a\b -> /mnt/e/a/b(不走 wslpath,反斜杠传参会丢)
function To-WslPath([string]$p) {
    $full = [System.IO.Path]::GetFullPath($p)
    if ($full -notmatch '^[A-Za-z]:\\') { throw "只支持盘符绝对路径:$full" }
    $drive = $full.Substring(0, 1).ToLower()
    $rest = $full.Substring(2) -replace '\\', '/'
    return "/mnt/$drive$rest"
}

# 从 CHANGELOG 抽出当前版本的段,给客户端「更新日志」用
function Get-UpdateLog([string]$v) {
    $cl = Join-Path $root 'CHANGELOG.md'
    if (-not (Test-Path $cl)) { throw "找不到 CHANGELOG.md:$cl" }
    $lines = Get-Content $cl
    $start = -1; $collected = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match "^## \[$([regex]::Escape($v))\]") { $start = $i; continue }
        if ($start -ge 0) {
            if ($lines[$i] -match '^## \[') { break }
            $collected += $lines[$i]
        }
    }
    if ($start -lt 0) { throw "CHANGELOG 里没有 [$v] 段,先补上再打包(客户端 UpdateLog.MD 和 MSI 都要它)" }
    return ("## [$v]" + ($collected -join "`r`n")).Trim()
}

# 源码指纹:项目自身 + Shared + 根目录构建配置文件,用来跳过没改过的端
function Get-SourceHash([string]$projectPath, [string]$repoRoot) {
    $dirs = @((Split-Path $projectPath -Parent), (Join-Path $repoRoot 'ZincXManagerShared')) | Select-Object -Unique
    $sb = [System.Text.StringBuilder]::new()
    foreach ($d in $dirs) {
        if (-not (Test-Path $d)) { continue }
        Get-ChildItem $d -Recurse -File -Include *.cs, *.csproj, *.axaml, *.json, *.resx -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } |
            Sort-Object FullName |
            ForEach-Object { [void]$sb.Append($_.FullName).Append(':').Append($_.LastWriteTimeUtc.Ticks).Append(';') }
    }
    foreach ($f in 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json', 'NuGet.config') {
        $fp = Join-Path $repoRoot $f
        if (Test-Path $fp) {
            [void]$sb.Append($fp).Append(':').Append((Get-Item $fp).LastWriteTimeUtc.Ticks).Append(';')
        }
    }
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($sb.ToString())
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLower() }
    finally { $sha.Dispose() }
}

# 版本号单一来源:所有项目都按 $Version 写一遍,保留原文件 BOM 状态
function Sync-Versions([string]$v) {
    $numeric = $v -replace '^[a-z]+', ''
    $targets = @(
        (Join-Path $root 'ZincXManagerClient\ZincXManagerClient.csproj'),
        (Join-Path $root 'ZincXManagerServer\ZincXManagerServer.csproj'),
        (Join-Path $root 'ZincXManagerShared\ZincXManagerShared.csproj'),
        (Join-Path $root 'ZincXManagerChat\ZincXManagerChat.csproj'),
        (Join-Path $root 'tests\ZincXManagerTests\ZincXManagerTests.csproj'),
        (Join-Path $official 'ZincXManagerOServer\ZincXManagerOServer.csproj'),
        (Join-Path $official 'ZincXManagerLicTool\ZincXManagerLicTool.csproj')
    )
    foreach ($p in $targets) {
        if (-not (Test-Path $p)) { continue }
        $t = [System.IO.File]::ReadAllText($p)
        $new = $t -replace '<Version>[^<]*</Version>', "<Version>$numeric</Version>"
        $new = $new -replace '<FileVersion>[^<]*</FileVersion>', "<FileVersion>$numeric.0</FileVersion>"
        $new = $new -replace '<InformationalVersion>[^<]*</InformationalVersion>', "<InformationalVersion>$v</InformationalVersion>"
        if ($new -ne $t) {
            $bytes = [System.IO.File]::ReadAllBytes($p)
            $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
            $enc = New-Object System.Text.UTF8Encoding($hasBom)
            [System.IO.File]::WriteAllText($p, $new, $enc)
            Info "版本同步:$(Split-Path $p -Leaf) -> $v"
        }
    }
}

# MSI 只认 x.y.z:third = 小版本*100 + 修复字母序号(a=1);三段都查 65535 上限
function Get-MsiVersion([string]$v) {
    if ($v -notmatch '^[a-z]?(\d+)\.(\d+)\.(\d+)([a-z]?)$') { throw "版本号 $v 不符合 [类型][大].[中].[小][极小]" }
    $major = [int]$Matches[1]; $minor = [int]$Matches[2]; $patch = [int]$Matches[3]
    $fix = if ($Matches[4]) { [int][char]$Matches[4] - [int][char]'a' + 1 } else { 0 }
    $third = $patch * 100 + $fix
    if ($major -gt 255 -or $minor -gt 255 -or $third -gt 65535) {
        throw "版本号 $v 换算成 MSI($major.$minor.$third)超过分段上限(255.255.65535)"
    }
    return "$major.$minor.$third"
}

# ---------------- 0/7 前置自检 ----------------
Step "0/7 前置自检"

if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw "需要 PowerShell 7+,当前 $($PSVersionTable.PSVersion.Major).$($PSVersionTable.PSVersion.Minor);ForEach-Object -Parallel 依赖它"
}
Info "PowerShell $($PSVersionTable.PSVersion)"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '找不到 dotnet,请确认 .NET SDK 10 已安装且在 PATH 里' }
if (-not (Test-Path $root)) { throw "找不到脚本目录:$root" }
New-Item -ItemType Directory -Path $out -Force | Out-Null

$needWsl = (-not $SkipLinux) -or (-not $SkipMac)
if ($needWsl -and -not (Get-Command wsl -ErrorAction SilentlyContinue)) {
    throw '需要 WSL 但没找到 wsl.exe;可用 -SkipLinux -SkipMac 跳过'
}

# ---------------- 1/7 版本 / 项目 / 任务 ----------------
Step "1/7 解析版本与任务"

if (-not $Version) {
    $csproj = Join-Path $root 'ZincXManagerServer\ZincXManagerServer.csproj'
    if (-not (Test-Path $csproj)) { throw "找不到 $csproj,请用 -Version 指定" }
    $text = Get-Content $csproj -Raw
    if ($text -match '<InformationalVersion>([^<]+)</InformationalVersion>') { $Version = $Matches[1] }
    else { throw '读不到版本号,请用 -Version 指定' }
}
Write-Host "版本 $Version,并行度 $Jobs" -ForegroundColor Green
Sync-Versions $Version

$winProjects = @(
    [pscustomobject]@{ Name = 'ZXMOS'; Project = (Join-Path $official 'ZincXManagerOServer\ZincXManagerOServer.csproj') },
    [pscustomobject]@{ Name = 'ZXMS';  Project = (Join-Path $root 'ZincXManagerServer\ZincXManagerServer.csproj') },
    [pscustomobject]@{ Name = 'ZXMC';  Project = (Join-Path $root 'ZincXManagerClient\ZincXManagerClient.csproj') },
    [pscustomobject]@{ Name = 'ZXMTL'; Project = (Join-Path $official 'ZincXManagerLicTool\ZincXManagerLicTool.csproj') },
    [pscustomobject]@{ Name = 'Tests'; Project = (Join-Path $root 'tests\ZincXManagerTests\ZincXManagerTests.csproj') }
)
if ($WindowsOnly.Count -gt 0) {
    $winProjects = @($winProjects | Where-Object { $WindowsOnly -contains $_.Name })
    if ($winProjects.Count -eq 0) { throw "-WindowsOnly 里没有匹配的产物名(可选:ZXMOS/ZXMS/ZXMC/ZXMTL/Tests)" }
}
foreach ($p in $winProjects) {
    if (-not (Test-Path $p.Project)) { throw "找不到项目:$($p.Project)" }
}
$needOfficial = @($winProjects | Where-Object { $_.Project.StartsWith($official, [System.StringComparison]::OrdinalIgnoreCase) })
if ($needOfficial.Count -gt 0 -and -not (Test-Path $official)) {
    throw "本次需要官方端项目但目录不存在:$official"
}
$winNames = @($winProjects | ForEach-Object { $_.Name })
Info "Windows 产物:$($winNames -join ', ')"

# 交付目录清单:序号就是目录前缀,新增端只加一行(Kind: win=Windows 产物目录, jar=模组包)
$liveTargets = @(
    [pscustomobject]@{ Name = 'ZXMOS'; Title = '官方服务端 ZXMOS'; Kind = 'win'; Exe = 'ZincXManagerOServer.exe' }
    [pscustomobject]@{ Name = 'ZXMS';  Title = '子服务端 ZXMS'; Kind = 'win'; Exe = 'ZincXManagerServer.exe' }
    [pscustomobject]@{ Name = 'ZXMC';  Title = '客户端 ZXMC'; Kind = 'win'; Exe = 'ZincXManagerClient.exe' }
    [pscustomobject]@{ Name = 'ZXMTL'; Title = '许可证工具 ZXMTL'; Kind = 'win'; Exe = 'ZincXManagerLicTool.exe' }
    [pscustomobject]@{ Name = 'Tests'; Title = '全量测试 ZincXManagerTests'; Kind = 'win'; Exe = 'ZincXManagerTests.exe' }
    [pscustomobject]@{ Name = 'ZXMM';  Title = '模组 ZXMM'; Kind = 'jar' }
)
$liveDirs = @{}
for ($idx = 0; $idx -lt $liveTargets.Count; $idx++) {
    $liveDirs[$liveTargets[$idx].Name] = '{0}-{1}' -f ($idx + 1), $liveTargets[$idx].Title
}
$verDir = Join-Path $Desktop $Version

$forceBuild = [bool]$Force
foreach ($p in $winProjects) {
    $p | Add-Member -NotePropertyName Hash -NotePropertyValue (Get-SourceHash $p.Project $root) -Force
}

# ---------------- 2/7 Windows AOT 并行 + Linux job 串行 ----------------
Step "2/7 Windows AOT 并行编译($($winProjects.Count) 个,并行度 $Jobs),Linux AOT 同时开跑"
$outDir = $out

# Linux 两个端共用一个 job 串行跑:ILCompiler 很吃内存,两路同时跑会 OOM 且日志只剩 Generating native code
$linuxJobs = @()
if (-not $SkipLinux) {
    $linuxPairs = foreach ($lp in @(
        [pscustomobject]@{ Name = 'ZXMS'; Project = (Join-Path $root 'ZincXManagerServer\ZincXManagerServer.csproj') },
        [pscustomobject]@{ Name = 'ZXMC'; Project = (Join-Path $root 'ZincXManagerClient\ZincXManagerClient.csproj') }
    )) { $lp | Add-Member -NotePropertyName Hash -NotePropertyValue (Get-SourceHash $lp.Project $root) -Force -PassThru }

    $linuxJobs += Start-Job -ArgumentList $linuxPairs, $out, $WslDistro, $forceBuild -ScriptBlock {
        param($pairs, $outDir, $distro, $force)
        foreach ($lp in $pairs) {
            $name = $lp.Name; $project = $lp.Project; $hash = $lp.Hash
            # 旧的平铺产物可能已有相同源码指纹。
            if ($name -eq 'ZXMS') { $hash += '|single-file-lib' }
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $target = Join-Path $outDir "$name-linux-x64"
            $stamp = Join-Path $target '.buildhash'

            $existing = if (Test-Path $stamp) { Get-Content $stamp -Raw -ErrorAction SilentlyContinue } else { $null }
            if (-not $force -and $null -ne $existing -and $existing.Trim() -eq $hash) {
                Write-Host ("    {0,-6} 源码没变,跳过 (linux)" -f $name) -ForegroundColor DarkYellow
                continue
            }
            if (Test-Path $target) { Remove-Item $target -Recurse -Force }

            $full = [System.IO.Path]::GetFullPath($project)
            $wslProj = "/mnt/" + $full.Substring(0, 1).ToLower() + ($full.Substring(2) -replace '\\', '/')
            $fullOut = [System.IO.Path]::GetFullPath($target)
            $wslOut = "/mnt/" + $fullOut.Substring(0, 1).ToLower() + ($fullOut.Substring(2) -replace '\\', '/')
            $arc = "/tmp/zxm-arc-$($name.ToLower())"
            $log = Join-Path $outDir ("_log_linux_" + $name + ".txt")

            # B 方案:ZXMS 走 R2R,ZXMC 仍 AOT(理由同 Windows 分支)
            $aotFlag = if ($name -eq 'ZXMS') { 'false' } else { 'true' }
            if ($name -eq 'ZXMS') {
                $linuxPublish = @'
set -euo pipefail
project=$1
artifacts=$2
out=$3
publish_args=("$project" -c Release -f net10.0 -r linux-x64 "-p:PublishAot=$4"
    -p:PublishSingleFile=true --artifacts-path "$artifacts" --nologo
    "-p:RestoreSources=$(dirname "$(dirname "$project")")/_qa/lib-layout/feed")
timeout -k 5s 595s dotnet publish "${publish_args[@]}" -o "$out"

# 解包副本不能替代正式产物，否则插件目录会随 AppContext.BaseDirectory 移到解包目录。
work=$(mktemp -d /tmp/zxm-lib-extract.XXXXXXXX)
probe_pid=
cleanup() {
    if [[ -n $probe_pid ]]; then
        kill -TERM "$probe_pid" 2>/dev/null || true
        wait "$probe_pid" 2>/dev/null || true
    fi
    rm -rf -- "$work"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
timeout -k 5s 595s dotnet publish "${publish_args[@]}" -p:IncludeAllContentForSelfExtract=true -o "$work/probe"
cd "$work/probe"
printf '%s\n' 'name=lib-probe' 'configver=2' 'connectOS=0' 'linkname=0' \
    "czport=$((21500 + RANDOM % 400))" 'chatenabled=0' 'machine.require=1' > config.ini
DOTNET_BUNDLE_EXTRACT_BASE_DIR="$work/bundle" ZXM_NO_SINGLE_INSTANCE=1 \
    timeout -k 3s 120s ./ZincXManagerServer </dev/null > "$work/probe.out" 2> "$work/probe.err" &
probe_pid=$!

# 宿主先解包到临时目录，再原子改名。必须在宿主退出前复制正式目录。
shopt -s nullglob
mkdir "$out/lib"
for (( attempt=0; attempt<300; attempt++ )); do
    for candidate in "$work/bundle/ZincXManagerServer/"*/; do
        name=${candidate%/}
        name=${name##*/}
        if [[ $name =~ ^[[:xdigit:]]{4}$ || $name == *.tmp ]]; then continue; fi
        # lib 只供插件编译；宿主实现与契约均不从 bundle 加入引用集。
        dlls=()
        for dll in "$candidate"*.dll; do
            case ${dll##*/} in [Zz][Ii][Nn][Cc][Xx][Mm][Aa][Nn][Aa][Gg][Ee][Rr]*) continue ;; esac
            dlls+=("$dll")
        done
        if ((${#dlls[@]})); then
            cp -- "${dlls[@]}" "$out/lib/"
            break 2
        fi
    done
    if ! kill -0 "$probe_pid" 2>/dev/null; then break; fi
    sleep 0.4
done
rm -f -- "$out/lib/"*.r2r.dll
references=("$out/lib/"*.dll)
if ((${#references[@]} < 170)); then
    tail -n 10 "$work/probe.out" "$work/probe.err" >&2
    printf 'lib 装配后 DLL 数异常：%s\n' "${#references[@]}" >&2
    exit 1
fi
rm -f -- "$out/"*.pdb "$out/"*.xml
printf 'lib/ %s 个 DLL\n' "${#references[@]}"
'@
                wsl -d $distro --exec bash -c $linuxPublish -- $wslProj $arc $wslOut $aotFlag *> $log
            } else {
                wsl -d $distro -- bash -lc "dotnet publish '$wslProj' -c Release -f net10.0 -r linux-x64 -p:PublishAot=$aotFlag --artifacts-path '$arc' -o '$wslOut' --nologo" *> $log
            }
            if ($LASTEXITCODE -ne 0) {
                Get-Content $log -Tail 12 | ForEach-Object { Write-Host $_ -ForegroundColor Red }
                throw "$name linux publish 失败(日志:$log)"
            }
            Remove-Item $log -Force -ErrorAction SilentlyContinue
            Get-ChildItem $target -Filter *.dbg -File -ErrorAction SilentlyContinue | Remove-Item -Force
            $hash | Set-Content $stamp -Encoding ASCII
            $size = [math]::Round((Get-ChildItem $target -File -Recurse:($name -eq 'ZXMS') | Measure-Object Length -Sum).Sum / 1MB, 1)
            Write-Host ("    {0,-6} {1,5:N1}s  {2} MB (linux)" -f $name, $sw.Elapsed.TotalSeconds, $size) -ForegroundColor DarkGray
        }
    }
}

$winProjects | ForEach-Object -Parallel {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $target = Join-Path $using:outDir "$($_.Name)-win-x64"
    $stamp = Join-Path $target '.buildhash'

    $existing = if (Test-Path $stamp) { Get-Content $stamp -Raw -ErrorAction SilentlyContinue } else { $null }
    if (-not $using:forceBuild -and $null -ne $existing -and $existing.Trim() -eq $_.Hash) {
        Write-Host ("    {0,-6} 源码没变,跳过" -f $_.Name) -ForegroundColor DarkYellow
        return
    }
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    $log = Join-Path $using:outDir ("_log_" + $_.Name + ".txt")
    $arc = Join-Path $using:outDir ("_arc_" + $_.Name)
    if (Test-Path $arc) { Remove-Item $arc -Recurse -Force }

    # B 方案:ZXMS 必须走 R2R(插件靠 ALC 加载,只能在 JIT/R2R 下工作),其余端仍 AOT。
    # csproj 里 ZXMS 写的是 PublishAot=false,但命令行会压过 csproj,所以必须按项目显式传。
    # Tests 同 ZXMS:它要跑同一条插件编译管线与 ALC,且引用了 netstandard2.0 生成器(AOT 报 NETSDK1207)。
    $aotFlag = if ($_.Name -in @('ZXMS', 'Tests')) { 'false' } else { 'true' }
    # ZXMS 出单文件 exe:插件编译要的框架引用由同目录 lib\ 提供。csproj 那条 PublishSingleFile 不同会话改过,
    # 命令行显式传才稳(命令行压过 csproj)。
    # 数组要包一层 @(:if 块的单元素输出会被拆成标量,再 @ 展开就会逐字符拆开)
    $sfArgs = @(if ($_.Name -eq 'ZXMS') { '-p:PublishSingleFile=true' })
    dotnet publish $_.Project -c Release -f net10.0 -r win-x64 -p:PublishAot=$aotFlag @sfArgs --artifacts-path $arc -o $target --nologo *> $log
    if ($LASTEXITCODE -ne 0) {
        Get-Content $log -Tail 12 | ForEach-Object { Write-Host $_ -ForegroundColor Red }
        throw "$($_.Name) publish 失败(日志:$log)"
    }
    Remove-Item $log -Force -ErrorAction SilentlyContinue
    Remove-Item $arc -Recurse -Force -ErrorAction SilentlyContinue
    $_.Hash | Set-Content $stamp -Encoding ASCII
    $size = [math]::Round((Get-ChildItem $target -File | Measure-Object Length -Sum).Sum / 1MB, 1)
    Write-Host ("    {0,-6} {1,5:N1}s  {2} MB" -f $_.Name, $sw.Elapsed.TotalSeconds, $size) -ForegroundColor DarkGray
} -ThrottleLimit $Jobs

# ---------------- 2.5/7 聊天后端 ----------------
$chatProject = Join-Path $root 'ZincXManagerChat\ZincXManagerChat.csproj'
$zxmsWin = Join-Path $out 'ZXMS-win-x64'
if ((Test-Path $chatProject) -and ($winNames -contains 'ZXMS') -and (Test-Path $zxmsWin)) {
    Step "2.5/7 聊天后端(非 AOT 自包含单文件)"
    $chatLog = Join-Path $out '_log_chat.txt'
    $chatArc = Join-Path $out '_arc_ZXMChat'
    dotnet publish $chatProject -c Release -f net10.0 -r win-x64 --self-contained true `
        -p:PublishAot=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        --artifacts-path $chatArc -o $zxmsWin --nologo *> $chatLog
    if ($LASTEXITCODE -ne 0) {
        Get-Content $chatLog -Tail 20 | Out-Host
        throw '聊天后端 publish 失败'
    }
    Remove-Item $chatLog -Force -ErrorAction SilentlyContinue
    Remove-Item $chatArc -Recurse -Force -ErrorAction SilentlyContinue
    $chatExe = Join-Path $zxmsWin 'ZincXManagerChat.exe'
    if (-not (Test-Path $chatExe)) { throw "聊天后端产物缺失:$chatExe" }
    $chatSize = [math]::Round((Get-Item $chatExe).Length / 1MB, 1)
    Info "ZincXManagerChat.exe  $chatSize MB"
} else {
    Step "2.5/7 跳过聊天后端"
}

# ---------------- 2.6/7 ZXMS lib 装配 ----------------
# 单文件下 TPA 指向 exe 内部,File.Exists 全 false,Roslyn 拿不到框架程序集,插件全报 CS0518。
# lib\ 里的 dll 只给 Roslyn 当引用库,不参与运行时加载(宿主仍从 exe 内的 bundle 加载)。
# 解包必须另发一份带 IncludeAllContentForSelfExtract 的副本、跑一次:正式 exe 不能带那个开关,
# 带了解包开关运行期会把 AppContext.BaseDirectory 搬到 %TEMP%\,plugins\ 与 logs\ 全跑偏。
if (($winNames -contains 'ZXMS') -and (Test-Path $zxmsWin)) {
    Step "2.6/7 ZXMS lib 装配(从单文件 exe 解包取 Roslyn 引用库)"
    $sfArc = Join-Path $out '_arc_ZXMS_sfx'
    $sfOut = Join-Path $out '_zxms_sfx'
    $bundleRoot = Join-Path $out '_zxms_bundle'
    foreach ($d in @($sfArc, $sfOut, $bundleRoot)) {
        if (Test-Path $d) { Remove-Item $d -Recurse -Force }
    }
    New-Item -ItemType Directory -Path $sfOut -Force | Out-Null
    $sfLog = Join-Path $out '_log_ZXMS_sfx.txt'
    $sfProj = Join-Path $root 'ZincXManagerServer\ZincXManagerServer.csproj'
    dotnet publish $sfProj -c Release -f net10.0 -r win-x64 -p:PublishAot=false -p:PublishSingleFile=true `
        -p:IncludeAllContentForSelfExtract=true --artifacts-path $sfArc -o $sfOut --nologo *> $sfLog
    if ($LASTEXITCODE -ne 0) {
        Get-Content $sfLog -Tail 20 | Out-Host
        throw 'ZXMS 解包副本 publish 失败'
    }
    Remove-Item $sfLog -Force -ErrorAction SilentlyContinue

    # 解包只要程序起来一次;缺 connectOS=0 会停在「输入1/0」等 stdin,看起来起来了其实没解包
    $probePort = 21000 + (Get-Random -Minimum 500 -Maximum 900)
    $cfgPath = Join-Path $sfOut 'config.ini'
    [IO.File]::WriteAllLines($cfgPath, @(
        'name=lib-probe'
        'connectOS=0'
        'configver=2'
        'officialcheck=0'
        "czport=$probePort"
        'machine.require=1'
    ))
    $probeExe = Join-Path $sfOut 'ZincXManagerServer.exe'
    if (-not (Test-Path $probeExe)) { throw "解包副本产物缺失:$probeExe" }

    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $bundleRoot
    $probe = $null
    $libDir = Join-Path $zxmsWin 'lib'
    $probeOut = Join-Path $sfOut '_probe.out'
    $probeErr = Join-Path $sfOut '_probe.err'
    if (Test-Path $libDir) { Remove-Item $libDir -Recurse -Force }
    New-Item -ItemType Directory -Path $libDir -Force | Out-Null
    try {
        $probe = Start-Process -FilePath $probeExe -WorkingDirectory $sfOut -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput $probeOut -RedirectStandardError $probeErr
        # 宿主先在 4 位十六进制的临时目录里解包,解完再改名成正式随机名;临时名不能拿来拷
        $deadline = (Get-Date).AddSeconds(120)
        $copied = 0
        while ((Get-Date) -lt $deadline) {
            $cands = @(Get-ChildItem $bundleRoot -Directory -ErrorAction SilentlyContinue |
                ForEach-Object { Get-ChildItem $_.FullName -Directory -ErrorAction SilentlyContinue } |
                Where-Object { $_.Name -notmatch '^[0-9a-f]{4}$' -and $_.Name -notlike '*.tmp' })
            foreach ($cand in $cands) {
                # 与 Linux 分支一致：宿主自有程序集不进入插件编译引用集。
                $src = @(Get-ChildItem $cand.FullName -File -Filter '*.dll' -ErrorAction SilentlyContinue |
                    Where-Object { $_.BaseName -notlike 'ZincXManager*' })
                if ($src.Count -lt 150) { continue }
                try {
                    $src | Copy-Item -Destination $libDir -Force -ErrorAction Stop
                } catch {
                    # 解包目录可能正在改名/被清,下一轮重找
                }
                $copied = @(Get-ChildItem $libDir -File -Filter '*.dll' -ErrorAction SilentlyContinue).Count
                if ($copied -ge 150) { break }
            }
            if ($copied -ge 150) { break }
            Start-Sleep -Milliseconds 400
        }
        if ($copied -lt 150) {
            $alive = if ($probe.HasExited) { "已退出,退出码 $($probe.ExitCode)" } else { '还在跑' }
            $dump = @(Get-ChildItem $bundleRoot -Directory -Recurse -ErrorAction SilentlyContinue |
                ForEach-Object { "$($_.FullName)  dll=$((Get-ChildItem $_.FullName -File -Filter '*.dll' -ErrorAction SilentlyContinue).Count)" })
            if (Test-Path $probeErr) { try { Get-Content $probeErr -Tail 10 | Out-Host } catch { } }
            throw "解包取 dll 失败(拿到 $copied 个);宿主$alive;目录:`n$($dump -join "`n")"
        }
    } finally {
        if ($probe -and -not $probe.HasExited) { Stop-Process -Id $probe.Id -Force -ErrorAction SilentlyContinue }
        Remove-Item Env:\DOTNET_BUNDLE_EXTRACT_BASE_DIR -ErrorAction SilentlyContinue
    }

    # 复合 R2R 镜像(RTR0)在 bundle 里是独立条目,R2R 原生代码已跟着宿主 dll 走;删掉省 100 MB 以上,
    # 实测插件照样编译通过
    Get-ChildItem $libDir -Filter '*.r2r.dll' -File | Remove-Item -Force
    # 根目录只留 exe + 契约程序集(契约是 ExcludeFromSingleFile,单文件下必须在 exe 旁边)
    Get-ChildItem $zxmsWin -File -Filter '*.pdb' | Remove-Item -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $zxmsWin 'ZincXManager.PluginApi.xml') -Force -ErrorAction SilentlyContinue
    $libCount = (Get-ChildItem $libDir -Filter '*.dll' -File).Count
    if ($libCount -lt 170) { throw "lib 装配后 dll 数异常:$libCount" }
    $libMb = [math]::Round((Get-ChildItem $libDir -File | Measure-Object Length -Sum).Sum / 1MB, 1)
    Info "lib\ $libCount 个 dll  $libMb MB"
    Remove-Item $sfArc, $sfOut, $bundleRoot -Recurse -Force -ErrorAction SilentlyContinue
}

# ---------------- 3/7 等 Linux job ----------------
if ($linuxJobs.Count -gt 0) {
    Step "3/7 等 Linux AOT 收尾"
    $failed = $false
    foreach ($j in $linuxJobs) {
        Receive-Job $j -Wait | Out-Host
        $state = $j.State
        Remove-Job $j -Force
        if ($state -eq 'Failed') { $failed = $true }
    }
    if ($failed) { throw 'Linux AOT 失败,见上方红字' }
} else {
    Step "3/7 跳过 Linux"
}

# ---------------- 4/7 macOS ----------------
if (-not $SkipMac) {
    Step "4/7 macOS(自包含单文件,osx-arm64 + osx-x64)"
    $macProjects = @(
        [pscustomobject]@{ Name = 'ZXMS'; Project = (Join-Path $root 'ZincXManagerServer\ZincXManagerServer.csproj') },
        [pscustomobject]@{ Name = 'ZXMC'; Project = (Join-Path $root 'ZincXManagerClient\ZincXManagerClient.csproj') }
    )
    $macRids = @(@{ Rid = 'osx-arm64'; Tag = 'macOS-arm64' }, @{ Rid = 'osx-x64'; Tag = 'macOS-x64' })
    $macPairs = foreach ($p in $macProjects) {
        foreach ($r in $macRids) {
            [pscustomobject]@{ Name = $p.Name; Project = $p.Project; Rid = $r.Rid; Tag = $r.Tag
                Hash = (Get-SourceHash $p.Project $root) + '|' + $r.Rid }
        }
    }
    $macPairs | ForEach-Object -Parallel {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $target = Join-Path $using:outDir "$($_.Name)-$($_.Tag)"
        $stamp = Join-Path $target '.buildhash'

        $existing = if (Test-Path $stamp) { Get-Content $stamp -Raw -ErrorAction SilentlyContinue } else { $null }
        if (-not $using:forceBuild -and $null -ne $existing -and $existing.Trim() -eq $_.Hash) {
            Write-Host ("    {0,-6} {1,-12} 源码没变,跳过" -f $_.Name, $_.Tag) -ForegroundColor DarkYellow
            return
        }
        if (Test-Path $target) { Remove-Item $target -Recurse -Force }
        $log = Join-Path $using:outDir ("_log_mac_" + $_.Name + "_" + $_.Tag + ".txt")
        $arc = Join-Path $using:outDir ("_arc_mac_" + $_.Name + "_" + $_.Tag)
        if (Test-Path $arc) { Remove-Item $arc -Recurse -Force }

        # csproj 里写死了 PublishAot,这里必须显式关掉,否则报 Cross-OS native compilation is not supported
        dotnet publish $_.Project -c Release -f net10.0 -r $_.Rid --self-contained true `
            -p:PublishAot=false -p:PublishSingleFile=true `
            --artifacts-path $arc -o $target --nologo *> $log
        if ($LASTEXITCODE -ne 0) {
            Get-Content $log -Tail 12 | ForEach-Object { Write-Host $_ -ForegroundColor Red }
            throw "$($_.Name) $($_.Tag) publish 失败(日志:$log)"
        }
        Remove-Item $log -Force -ErrorAction SilentlyContinue
        Remove-Item $arc -Recurse -Force -ErrorAction SilentlyContinue
        $_.Hash | Set-Content $stamp -Encoding ASCII
        $size = [math]::Round((Get-ChildItem $target -File | Measure-Object Length -Sum).Sum / 1MB, 1)
        Write-Host ("    {0,-6} {1,-12} {2,5:N1}s  {3} MB" -f $_.Name, $_.Tag, $sw.Elapsed.TotalSeconds, $size) -ForegroundColor DarkGray
    } -ThrottleLimit $Jobs
} else {
    Step "4/7 跳过 macOS"
}

# ---------------- 5/7 模组 jar + 客户端更新日志 ----------------
Step "5/7 模组 jar + 客户端更新日志"

$jar = $null
foreach ($candidate in @($modDir, $modDirAlt)) {
    if (-not $candidate) { continue }
    $libs = Join-Path $candidate 'build\libs'
    if (-not (Test-Path $libs)) { continue }
    $jar = Get-ChildItem $libs -Filter "ZXMM-$Version.jar" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($jar) { break }
}
if (-not $jar) { throw "没有 build\libs\ZXMM-$Version.jar,先去模组工程 gradle build(找过 $modDir 与 $modDirAlt)" }
Copy-Item $jar.FullName (Join-Path $out $jar.Name) -Force
Info "$($jar.Name) ($([math]::Round($jar.Length/1KB,1)) KB)"

$updateLog = Get-UpdateLog $Version
$clientWin = Join-Path $out 'ZXMC-win-x64'
if (($winNames -contains 'ZXMC') -and (Test-Path $clientWin)) {
    $updateLog | Set-Content (Join-Path $clientWin 'UpdateLog.MD') -Encoding UTF8
    $clientDesktopDir = Join-Path $verDir $liveDirs['ZXMC']
    New-Item -ItemType Directory -Path $clientDesktopDir -Force | Out-Null
    $updateLog | Set-Content (Join-Path $clientDesktopDir 'UpdateLog.MD') -Encoding UTF8
    Info 'UpdateLog.MD 已写入 publish\ZXMC-win-x64 与版本目录'
} else {
    Warn 'ZXMC 未参与或无产物,跳过 Windows 客户端 UpdateLog.MD'
}

$pkgDir = Join-Path $Desktop '安装包'
New-Item -ItemType Directory -Path $pkgDir -Force | Out-Null

# 说明.txt 只在首行版本与本次一致时才塞进安装包:桌面那份长期停在 b0.3.2a,混进包里就是错文档
$readme = Join-Path $Desktop '说明.txt'
$readmeOk = $false
if (-not (Test-Path $readme)) {
    Warn "说明.txt 不存在:$readme"
} elseif ((Get-Content $readme -TotalCount 1) -notmatch [regex]::Escape($Version)) {
    Warn "说明.txt 首行不是 $Version,跳过嵌入(先更新说明再打包)"
} else {
    $readmeOk = $true
}

# ---------------- 6/7 安装包(MSI + zip + tar.gz) ----------------
if (-not $SkipInstaller) {
    Step "6/7 MSI 暂存目录"
    $stage = Join-Path $out 'stage\msi'
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $stage -Force | Out-Null

    $stageFiles = 'ZincXManagerClient.exe', 'libSkiaSharp.dll', 'av_libglesv2.dll', 'libHarfBuzzSharp.dll', 'UpdateLog.MD'
    $missing = @($stageFiles | Where-Object { -not (Test-Path (Join-Path $clientWin $_)) })
    if (($winNames -notcontains 'ZXMC') -or -not (Test-Path $clientWin) -or $missing.Count -gt 0) {
        if ($missing.Count -gt 0) { Warn "MSI 暂存缺文件:$($missing -join ', ')" }
        Warn '跳过 MSI(ZXMC 未参与/产物缺失)'
    } else {
        foreach ($f in $stageFiles) { Copy-Item (Join-Path $clientWin $f) $stage -Force }
        if ($readmeOk) { Copy-Item $readme $stage -Force }

        Step "6.5/7 MSI + 便携 zip + Linux tar.gz + macOS tar.gz"
        $msiVersion = Get-MsiVersion $Version
        $msi = Join-Path $pkgDir "ZincXManagerClient-$Version-x64.msi"
        $msiArgs = @('build', (Join-Path $root 'installer\zxmc.wxs'), '-o', $msi, '-ext', 'WixToolset.UI.wixext',
            '-d', "Version=$msiVersion", '-d', "StageDir=$stage", '-d', "IconPath=$(Join-Path $root 'assets\zxm.ico')")
        # 没有当版说明.txt 就不往 MSI 里放,否则 wxs 里那个 File 会编译失败
        if ($readmeOk) { $msiArgs += @('-d', 'ReadmeExists=1') }
        wix @msiArgs | Out-Host
        Assert-LastExit 'wix build'
        Get-ChildItem $pkgDir -Filter '*.wixpdb' -File | Remove-Item -Force
        if (-not (Test-Path $msi)) { throw "MSI 未生成:$msi" }
        $script:generatedPackages.Add($msi)
        Info "ZincXManagerClient-$Version-x64.msi (MSI $msiVersion)"
    }
} else {
    Step "6/7 跳过安装包"
}

# 便携 zip / Linux tar.gz / macOS tar.gz
if (-not $SkipInstaller) {
    # 便携 zip(ZXMC)
    if (($winNames -contains 'ZXMC') -and (Test-Path $clientWin)) {
        $portableStage = Join-Path $out 'stage\portable'
        if (Test-Path $portableStage) { Remove-Item $portableStage -Recurse -Force }
        New-Item -ItemType Directory -Path $portableStage -Force | Out-Null
        Get-ChildItem $clientWin -File | Where-Object { $_.Extension -notin '.pdb', '.log' } | Copy-Item -Destination $portableStage -Force
        if ($readmeOk) { Copy-Item $readme $portableStage -Force }

        $portable = Join-Path $pkgDir "ZincXManagerClient-$Version-win-x64-portable.zip"
        if (Test-Path $portable) { Remove-Item $portable -Force }
        Compress-Archive -Path (Join-Path $portableStage '*') -DestinationPath $portable -CompressionLevel Optimal
        $script:generatedPackages.Add($portable)
        Info "ZincXManagerClient-$Version-win-x64-portable.zip"
    } else {
        Warn '跳过便携 zip(ZXMC 未参与或无产物)'
    }

    # ZXMS / Tests win zip
    foreach ($pair in @(@('ZXMS', "ZincXManagerServer-$Version-win-x64.zip"), @('Tests', "ZincXManagerTests-$Version-win-x64.zip"))) {
        $name = $pair[0]; $zipName = $pair[1]
        if ($winNames -notcontains $name) { Info "跳过 $name zip(本次未参与)"; continue }
        $src = Join-Path $out "$name-win-x64"
        if (-not (Test-Path $src)) { Warn "跳过 $name zip(源目录缺失:$src)"; continue }
        $zip = Join-Path $pkgDir $zipName
        if (Test-Path $zip) { Remove-Item $zip -Force }
        # lib\ 必须整目录进包:ZXMS 单文件形态下插件编译靠它。直接喂子目录里的文件给
        # Compress-Archive 会被摊平到包根,所以先拼一个暂存目录再整包压。
        $zipStage = Join-Path $out "stage\zip-$name"
        if (Test-Path $zipStage) { Remove-Item $zipStage -Recurse -Force }
        New-Item -ItemType Directory -Path $zipStage -Force | Out-Null
        Get-ChildItem $src -File | Where-Object { $_.Extension -ne '.pdb' } | Copy-Item -Destination $zipStage -Force
        $srcLib = Join-Path $src 'lib'
        if (Test-Path $srcLib) {
            Copy-Item $srcLib -Destination $zipStage -Recurse -Force
        }
        $files = Get-ChildItem $zipStage -File
        if (-not $files) { Warn "跳过 $name zip(源目录为空)"; continue }
        Compress-Archive -Path (Join-Path $zipStage '*') -DestinationPath $zip -CompressionLevel Optimal
        Remove-Item $zipStage -Recurse -Force -ErrorAction SilentlyContinue
        $script:generatedPackages.Add($zip)
        Info $zipName
    }

    # Linux tar.gz
    if (-not $SkipLinux) {
        foreach ($pair in @(@('ZXMS', "ZincXManagerServer-$Version-linux-x64.tar.gz"), @('ZXMC', "ZincXManagerClient-$Version-linux-x64.tar.gz"))) {
            $name = $pair[0]; $tarName = $pair[1]
            $src = Join-Path $out "$name-linux-x64"
            if (-not (Test-Path $src)) { Warn "跳过 $name linux tar.gz(产物缺失:$src)"; continue }
            $tarPath = Join-Path $pkgDir $tarName
            if (Test-Path $tarPath) { Remove-Item $tarPath -Force }
            $wslSrc = To-WslPath $src
            $wslDst = To-WslPath $tarPath
            # /mnt/e 是 drvfs,chmod 改不动权限(报 Operation not permitted);包内权限由 tar --mode=755 统一设定,
            # 所以这里把 chmod 降级成尽力而为,失败不阻断打包
            wsl -d $WslDistro -- bash -lc "cd '$wslSrc' && (chmod 755 * 2>/dev/null || true) && tar --mode=755 -czf '$wslDst' *" | Out-Host
            Assert-LastExit "tar $name"
            if (-not (Test-Path $tarPath)) { throw "Linux tar 未生成:$tarPath" }
            $script:generatedPackages.Add($tarPath)
            Info $tarName
        }
    }

    # macOS tar.gz
    if (-not $SkipMac) {
        $signer = Join-Path $env:TEMP 'rsign.exe'
        if ($rcodesignPath -and (Test-Path $rcodesignPath)) {
            # 火绒会拦 rcodesign.exe 的原位写入(os error 5),复制成 rsign.exe 再跑
            Copy-Item $rcodesignPath $signer -Force
        } else {
            Warn "没找到 rcodesign,跳过 macOS 签名(只出未签名的 .app);需要签名就用 -Rcodesign 指定,或设环境变量 ZXM_RCODESIGN"
        }

        # WSL 里的 Linux 版 rcodesign(musl 静态链接),与 Windows 版同为 0.29.0
        $linuxRcodesign = '/home/exit/codesign/apple-codesign-0.29.0-x86_64-unknown-linux-musl/rcodesign'

        $shortVersion = ($Version -replace '^[a-z]', '') -replace '([a-z]+)$', ''

        foreach ($tag in 'macOS-arm64', 'macOS-x64') {
            $src = Join-Path $out "ZXMC-$tag"
            if (-not (Test-Path $src)) { Warn "跳过 ZXMC $tag(产物缺失:$src)"; continue }

            # 客户端 .app 内也要有 UpdateLog.MD,否则客户端「更新日志」页空白
            $updateLog | Set-Content (Join-Path $src 'UpdateLog.MD') -Encoding UTF8

            $app = Join-Path $src 'ZincXManager.app'
            if (Test-Path $app) { Remove-Item $app -Recurse -Force }
            $macos = Join-Path $app 'Contents\MacOS'
            New-Item -ItemType Directory -Path $macos -Force | Out-Null
            New-Item -ItemType Directory -Path (Join-Path $app 'Contents\Resources') -Force | Out-Null

            Get-ChildItem $src -File |
                Where-Object { $_.Name -eq 'ZincXManagerClient' -or $_.Extension -eq '.dylib' -or $_.Name -eq 'UpdateLog.MD' } |
                Copy-Item -Destination $macos -Force
            if (-not (Test-Path (Join-Path $macos 'ZincXManagerClient'))) {
                Warn "ZXMC $tag 目录里没有 ZincXManagerClient,跳过 .app"
                continue
            }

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
    <key>CFBundleShortVersionString</key><string>$shortVersion</string>
    <key>CFBundleVersion</key><string>$shortVersion</string>
    <key>LSMinimumSystemVersion</key><string>11.0</string>
    <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
"@
            $plist | Set-Content (Join-Path $app 'Contents\Info.plist') -Encoding UTF8
            'APPL????' | Set-Content (Join-Path $app 'Contents\PkgInfo') -Encoding ASCII -NoNewline

            $tar = Join-Path $pkgDir "ZincXManagerClient-$Version-$tag.tar.gz"
            if (Test-Path $tar) { Remove-Item $tar -Force }
            $wslApp = To-WslPath $src
            $wslTar = To-WslPath $tar

            # 先在 WSL 原生盘签+打包:/mnt/e 是 drvfs,chmod 与 rcodesign 改权限位一律报 Operation not permitted,
            # 所以在 /home 下重建一份再动它
            $wslWork = "/home/exit/zxm-pack/$tag"
            # 用 tar 管道而不是 cp:cp 会把 drvfs 上 0777 无 x 位的属性原样带过去,解出来执行不了
            $signLog = wsl -d $WslDistro -- bash -lc "set -o pipefail; rm -rf '$wslWork'; mkdir -p '$wslWork' && tar -cf - -C '$wslApp' ZincXManager.app | tar -xf - -C '$wslWork' && cd '$wslWork' && '$linuxRcodesign' sign ZincXManager.app" 2>&1 | Out-String
            $signExit = $LASTEXITCODE
            $signedInWsl = ($signExit -eq 0)
            if ($signedInWsl) {
                # 退出码 0 也要实查封印文件:rcodesign 会静默跳过非 Mach-O 条目,只看返回码会误判成已签
                wsl -d $WslDistro -- bash -lc "[ -f '$wslWork/ZincXManager.app/Contents/_CodeSignature/CodeResources' ]" | Out-Null
                if ($LASTEXITCODE -ne 0) {
                    Warn "WSL rcodesign 退出码 0 但没生成 _CodeSignature($tag),按未签名处理"
                } else {
                    Info "$tag .app 已在 WSL 原生盘 ad-hoc 签名"
                    # 把 rcodesign 的关键输出留在日志里:只看退出码看不出哪些文件被跳过封印
                    $signLog.Trim() -split "`n" | Where-Object { $_ -match 'signing bundle at|non Mach-O|signing Mach-O|signing main' } |
                        ForEach-Object { Info "  $($_.Trim())" }
                }
                wsl -d $WslDistro -- bash -lc "tar --mode=755 -czf '$wslTar' -C '$wslWork' ZincXManager.app" | Out-Host
                Assert-LastExit "tar ZXMC $tag(wsl)"
                if (-not (Test-Path $tar)) { throw "mac tar 未生成:$tar" }
                $script:generatedPackages.Add($tar)
                Info "ZXMC $tag"
                wsl -d $WslDistro -- bash -lc "rm -rf '$wslWork'" | Out-Null
            } else {
                # 退出码非 0 只 Warn 不中断(保留原有容错),stderr 原文进日志
                Warn "WSL rcodesign 签名失败($tag,退出码$signExit),回退 Windows 版。原始输出:$($signLog.Trim())"

                if (Test-Path $signer) {
                    & $signer sign $app 2>&1 | Select-Object -Last 3 | Out-Host
                    if ($LASTEXITCODE -ne 0) {
                        Warn "rcodesign 签名失败($tag),mac 上首次打开要手动右键→打开"
                    } elseif (-not (Test-Path (Join-Path $app 'Contents\_CodeSignature\CodeResources'))) {
                        Warn "rcodesign 退出码 0 但没生成 _CodeSignature($tag),按未签名处理"
                    } else {
                        Info "$tag .app 已 ad-hoc 签名"
                    }
                } else {
                    Warn "$tag .app 未签名(没找到 rcodesign)"
                }

                wsl -d $WslDistro -- bash -lc "rm -rf '$wslWork'" | Out-Null
                # /mnt/e 是 drvfs,chmod -R 改不动权限位(报 Operation not permitted);包内权限由 tar --mode=755 统一设定,
                # 所以这里把 chmod 降级成尽力而为,失败不阻断打包
                wsl -d $WslDistro -- bash -lc "(chmod -R 755 '$wslApp/ZincXManager.app' 2>/dev/null || true) && tar --mode=755 -czf '$wslTar' -C '$wslApp' ZincXManager.app" | Out-Host
                Assert-LastExit "tar ZXMC $tag"
                if (-not (Test-Path $tar)) { throw "mac tar 未生成:$tar" }
                $script:generatedPackages.Add($tar)
                Info "ZXMC $tag"
            }

            # 服务端:打整个目录内容,避免漏掉 dylib
            $srvSrc = Join-Path $out "ZXMS-$tag"
            if (-not (Test-Path $srvSrc)) { Warn "跳过 ZXMS $tag(产物缺失:$srvSrc)"; continue }
            $srvTar = Join-Path $pkgDir "ZincXManagerServer-$Version-$tag.tar.gz"
            if (Test-Path $srvTar) { Remove-Item $srvTar -Force }
            $wslSrv = To-WslPath $srvSrc
            $wslSrvTar = To-WslPath $srvTar
            # 同上:chmod 只是尽力而为,权限由 tar --mode=755 设定
            wsl -d $WslDistro -- bash -lc "(chmod -R 755 '$wslSrv' 2>/dev/null || true) && tar --mode=755 --exclude='.buildhash' -czf '$wslSrvTar' -C '$wslSrv' ." | Out-Host
            Assert-LastExit "tar ZXMS $tag"
            if (-not (Test-Path $srvTar)) { throw "mac tar 未生成:$srvTar" }
            $script:generatedPackages.Add($srvTar)
            Info "ZXMS $tag"
        }
    }
}

# ---------------- 7/7 刷新版本目录 + SHA256 ----------------
Step "7/7 刷新版本目录"

foreach ($t in $liveTargets) {
    $dirName = $liveDirs[$t.Name]
    $dst = Join-Path $verDir $dirName

    if ($t.Kind -eq 'jar') {
        New-Item -ItemType Directory -Path $dst -Force | Out-Null
        Get-ChildItem $dst -File -Filter 'ZXMM-*.jar' | Where-Object { $_.Name -ne $jar.Name } | Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem $dst -File -Filter '说明.txt.bak-*' | Remove-Item -Force -ErrorAction SilentlyContinue
        Copy-Item $jar.FullName $dst -Force
        Info "$dirName ($($jar.Name))"
        continue
    }

    if ($winNames -notcontains $t.Name) { Info "跳过 $dirName(本次未参与 Windows 构建)"; continue }
    $src = Join-Path $out "$($t.Name)-win-x64"
    if (-not (Test-Path $src)) { Warn "$dirName 源目录缺失:$src"; continue }

    # 发布目录只放编译产物:就地运行留下的日志/数据/插件/缓存/凭证先清掉
    foreach ($junkDir in @('logs', 'Data', 'plugins', 'cache')) {
        $junkPath = Join-Path $dst $junkDir
        if (Test-Path $junkPath) { Remove-Item $junkPath -Recurse -Force -ErrorAction SilentlyContinue }
    }
    New-Item -ItemType Directory -Path $dst -Force | Out-Null
    foreach ($pattern in @('*.log', '*.lock', '*.dat', '*.lic', '*.key', '*.pem', '*.bak-*', 'config.ini', 'users.json', 'OfficialKey.cs', '.buildhash')) {
        Get-ChildItem $dst -File -Filter $pattern -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }
    # 只拷编译产物:.json 是 Tests 这类非单文件形态运行必需的(deps/runtimeconfig)
    $exts = @('.exe', '.dll', '.pdb', '.MD')
    if ($t.Name -eq 'Tests') { $exts += '.json' }
    Get-ChildItem $src -File | Where-Object { $_.Extension -in $exts } | Copy-Item -Destination $dst -Force

    if ($t.Name -eq 'ZXMS') {
        # 换形态后根目录不该再有平铺 dll / pdb;清掉旧形态同步留下的残留(契约程序集必须留)
        Get-ChildItem $dst -File -Filter '*.dll' |
            Where-Object { $_.Name -ne 'ZincXManagerShared.dll' } |
            Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem $dst -File -Filter '*.pdb' | Remove-Item -Force -ErrorAction SilentlyContinue
        Remove-Item (Join-Path $dst 'ZincXManager.PluginApi.xml') -Force -ErrorAction SilentlyContinue
        # lib\ 整目录进包(插件编译依赖),漏了插件跑不起来
        $srcLib = Join-Path $src 'lib'
        if (Test-Path $srcLib) {
            $dstLib = Join-Path $dst 'lib'
            if (Test-Path $dstLib) { Remove-Item $dstLib -Recurse -Force }
            New-Item -ItemType Directory -Path $dstLib -Force | Out-Null
            Get-ChildItem $srcLib -File | Copy-Item -Destination $dstLib -Force
        }
    } else {
        # 语言资源等子目录整棵拷;运行期目录上面已排除
        foreach ($sub in @(Get-ChildItem $src -Directory | Where-Object { $_.Name -notin @('logs', 'Data', 'plugins', 'cache') })) {
            $dstSub = Join-Path $dst $sub.Name
            if (Test-Path $dstSub) { Remove-Item $dstSub -Recurse -Force }
            Copy-Item $sub.FullName -Destination $dst -Recurse -Force
        }
    }
    Info $dirName
}

# SHA256:只算本次生成的包,不重复列历史包
if ($script:generatedPackages.Count -gt 0) {
    $lines = foreach ($f in $script:generatedPackages) {
        if (Test-Path $f) { "{0}  {1}" -f (Get-FileHash $f -Algorithm SHA256).Hash.ToLower(), (Split-Path $f -Leaf) }
    }
    if ($lines) {
        $lines | Set-Content (Join-Path $pkgDir 'SHA256.txt') -Encoding ASCII
        Info "SHA256.txt"
    }
}

# 安装包自动按版本归档:用户要求「打包的时候自动根据版本分类」
if ($script:generatedPackages.Count -gt 0) {
    $classifyScript = Join-Path $root '_classify-packages.ps1'
    if (-not (Test-Path $classifyScript)) {
        Warn "安装包分类脚本不存在,安装包留在 $pkgDir"
    } else {
        try {
            & $classifyScript -Root $pkgDir -ModDir (Join-Path $verDir $liveDirs['ZXMM'])
            Ok '安装包已按版本归档'
        } catch {
            # 不阻断:安装包已经在 $pkgDir,单独重跑分类脚本即可补齐
            Warn "安装包分类失败(安装包仍在 $pkgDir):$($_.Exception.Message)"
        }
    }
}

# ---------------- 7.5/8 硬校验:交付包必须是本次产物 ----------------
# 复核定了 B:不自动同步交付包,但两边对不上就让打包失败,不许「记着点」。
Step "7.5/8 校验交付包"

if ($SkipPackCheck) {
    Warn "按 -SkipPackCheck 跳过交付包校验"
}
elseif (-not (Test-Path $AotPack)) {
    Warn "没有交付包目录:$AotPack(跳过校验)"
}
else {
    $packProblems = New-Object System.Collections.Generic.List[string]
    foreach ($name in @($liveTargets | Where-Object { $_.Kind -eq 'win' } | ForEach-Object { $_.Name })) {
        if ($winNames -notcontains $name) { continue }
        $srcDir = Join-Path $out "$name-win-x64"
        if (-not (Test-Path $srcDir)) { continue }
        $dstDir = Join-Path (Join-Path $AotPack $Version) $liveDirs[$name]
        if (-not (Test-Path $dstDir)) { $packProblems.Add("缺目录 $($liveDirs[$name])"); continue }

        # 每个端只认自己的主 exe 名:ZXMS 目录里还并排放着 ZincXManagerChat.exe,
# 按「取第一个 exe」会校验到 Chat(交付包里没有),按名字取才不会误报也不会漏校验。
        $mainExe = @{
            'ZXMOS' = 'ZincXManagerOServer.exe'
            'ZXMS'  = 'ZincXManagerServer.exe'
            'ZXMC'  = 'ZincXManagerClient.exe'
            'ZXMTL' = 'ZincXManagerLicTool.exe'
            'Tests' = 'ZincXManagerTests.exe'
        }[$name]
        $srcExe = Join-Path $srcDir $mainExe
        if (-not (Test-Path $srcExe)) { continue }
        $dstExe = Join-Path $dstDir $mainExe
        if (-not (Test-Path $dstExe)) { $packProblems.Add("$($liveDirs[$name]) 里没有 $mainExe"); continue }

        $srcVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($srcExe).ProductVersion
        $dstVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dstExe).ProductVersion
        if ($dstVersion -ne $srcVersion) {
            $packProblems.Add("$($liveDirs[$name])\$mainExe 版本不一致:交付包 $dstVersion,本次 $srcVersion")
            continue
        }
        if ($dstVersion -notlike "$Version*") {
            $packProblems.Add("$($liveDirs[$name])\$mainExe 版本 $dstVersion 不是本次 $Version")
            continue
        }
        $srcHash = (Get-FileHash $srcExe -Algorithm SHA256).Hash
        $dstHash = (Get-FileHash $dstExe -Algorithm SHA256).Hash
        if ($srcHash -ne $dstHash) { $packProblems.Add("$($liveDirs[$name])\$mainExe 同名同版本但内容不同(交付包是旧的)") }
    }

    if ($packProblems.Count -gt 0) {
        Write-Host ""
        Write-Host "交付包与本次产物不一致,冒烟测试会测到旧包:" -ForegroundColor Red
        foreach ($p in $packProblems) { Write-Host "  - $p" -ForegroundColor Red }
        Write-Host "  手工同步 $AotPack 后重跑,或加 -SkipPackCheck 跳过" -ForegroundColor Red
        throw "交付包校验失败($($packProblems.Count) 项)"
    }
    Ok "交付包与本次产物一致"
}

# ---------------- 摘要 ----------------
$total.Stop()
Write-Host ""
Write-Host "产物目录:$out" -ForegroundColor DarkGray
Write-Host "交付目录:$verDir" -ForegroundColor DarkGray
Write-Host "安装包目录:$pkgDir" -ForegroundColor DarkGray
foreach ($f in $script:generatedPackages) {
    if (Test-Path $f) { Write-Host "  $(Split-Path $f -Leaf)" -ForegroundColor DarkGray }
}
if ($script:warnings.Count -gt 0) {
    Write-Host ""
    Write-Host "警告($($script:warnings.Count) 条):" -ForegroundColor Yellow
    foreach ($w in $script:warnings) { Write-Host "  - $w" -ForegroundColor Yellow }
}
Write-Host ""
Write-Host ("打包结束,用时 {0:N1} 分钟 {1:N0} 秒" -f $total.Elapsed.TotalMinutes, $total.Elapsed.TotalSeconds) -ForegroundColor Green