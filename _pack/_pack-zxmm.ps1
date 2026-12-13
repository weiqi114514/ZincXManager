#Requires -Version 7.0
<#
ZXM 模组打包：Gradle 构建 ZXMM，产出 jar 并落 _pack\out\<版本>\ZXMM-<版本>.jar，
同时在 _pack\Fastout\6-模组 ZXMM\ 放一份可直投 mods 的副本与配置模板。

示例：
  pwsh -File _pack-zxmm.ps1
  pwsh -File _pack-zxmm.ps1 -ModRoot ..\ZincXManagerMod
#>
param(
    [string]$Version,
    [string]$ModRoot,
    [string]$Gradle,
    [string]$JavaHome,
    [switch]$SkipBuild,
    [switch]$AllowVersionDrift,
    [string]$OutRoot,      # 产物目录，默认 <脚本目录>\out
    [string]$FastRoot,     # 解包镜像目录，默认 <脚本目录>\Fastout
    [string]$WorkRoot      # 中间物目录，默认 <脚本目录>\.work
)

. (Join-Path $PSScriptRoot '_pack-common.ps1')
if ($OutRoot -or $FastRoot -or $WorkRoot) { Set-PackRoots -OutRoot $OutRoot -FastRoot $FastRoot -WorkRoot $WorkRoot }

$ALL = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'macOS-x64', 'macOS-arm64')  # 仅用于统一提示，模组不分平台

Step '前置检查'
$mod = if ($ModRoot) { $ModRoot } elseif (Test-Path $script:ModRoot) { $script:ModRoot } else { Join-Path (Split-Path $script:RepoRoot -Parent) 'ZincXManagerMod' }
if (-not (Test-Path (Join-Path $mod 'build.gradle'))) { throw "找不到模组工程（build.gradle）：$mod" }
Info "模组工程 $mod"

$ver = Resolve-ZxmVersion -Override $Version
Info "版本 $($ver.Version)"
if ($ver.Drift.Count -gt 0) {
    $msg = '版本号不一致：' + ($ver.Drift -join '，')
    if (-not $AllowVersionDrift) { throw $msg + '；先统一或加 -AllowVersionDrift' }
    Warn $msg
}

# build.gradle 与 neoforge.mods.toml 的版本必须跟主仓对齐（toml 只许纯数字）
$bg = [IO.File]::ReadAllText((Join-Path $mod 'build.gradle'))
$m = [regex]::Match($bg, "version\s*=\s*'([^']+)'")
if (-not $m.Success) { throw 'build.gradle 里读不到 version = ' }
$modVer = $m.Groups[1].Value
Info "build.gradle 版本 $modVer"
if ($modVer -ne $ver.Version) { Warn "build.gradle 版本 $modVer 与主仓 $($ver.Version) 不一致" }

$toml = Join-Path $mod 'src\main\resources\META-INF\neoforge.mods.toml'
if (Test-Path $toml) {
    $tv = [regex]::Match([IO.File]::ReadAllText($toml), 'version\s*=\s*"([^"]*)"')
    if ($tv.Success -and $tv.Groups[1].Value -notmatch '^\d+\.\d+\.\d+$') {
        Warn "neoforge.mods.toml 的 version=$($tv.Groups[1].Value) 不是纯数字，NeoForge 会拒绝加载"
    }
}

$verOut = Join-Path $script:OutRoot $ver.Version
if (-not (Test-Path $verOut)) { New-Item -ItemType Directory -Path $verOut -Force | Out-Null }
$jarName = "ZXMM-$($ver.Version).jar"
$jarOut = Join-Path $verOut $jarName
$jarSrc = Join-Path $mod "build\libs\$jarName"

if ($SkipBuild) {
    if (-not (Test-Path $jarSrc)) { throw "-SkipBuild 但找不到 $jarSrc" }
    Ok "跳过构建，复用 $jarSrc"
} else {
    Step '1/2 Gradle 构建'
    if (-not $JavaHome) {
        # 不写死绝对路径：从环境变量取，取不到就让调用方用 -JavaHome 指过来
        foreach ($cand in @($env:JDK21_HOME, $env:JAVA_HOME, $env:JAVA_HOME_21_X64)) {
            if ($cand -and (Test-Path (Join-Path $cand 'bin\java.exe'))) { $JavaHome = $cand; break }
        }
    }
    if (-not $JavaHome) { throw '找不到 JDK 21：设 -JavaHome 或环境变量 JAVA_HOME' }
    $env:JAVA_HOME = $JavaHome
    Info "JAVA_HOME=$JavaHome"

    if (-not $Gradle) {
        # 不再写死安装路径：PATH 上的 gradle → GRADLE_HOME → 工程自带 gradlew
        $cands = @()
        $onPath = Get-Command gradle.bat -ErrorAction SilentlyContinue
        if (-not $onPath) { $onPath = Get-Command gradle -ErrorAction SilentlyContinue }
        if ($onPath) { $cands += $onPath.Source }
        if ($env:GRADLE_HOME) { $cands += (Join-Path $env:GRADLE_HOME 'bin\gradle.bat') }
        $cands += (Join-Path $mod 'gradlew.bat')
        foreach ($cand in $cands) {
            if ($cand -and (Test-Path $cand)) { $Gradle = $cand; break }
        }
    }
    if (-not $Gradle) { throw '找不到 gradle：设 -Gradle 或把 gradle 放进 PATH' }
    Info "gradle $Gradle"

    $sw = [Diagnostics.Stopwatch]::StartNew()
    # 不能直接 & gradle.bat：Gradle 守护进程会继承 stdout 管道，管道永远等不到 EOF，
    # 脚本会一直挂着（守护进程空闲监听也算在跑）。改用文件重定向 + -Wait 收退出码。
    $tmpOut = Join-Path $script:LogDir 'zxmm-gradle.out'
    $tmpErr = Join-Path $script:LogDir 'zxmm-gradle.err'
    $proc = Start-Process -FilePath 'cmd.exe' -Wait -PassThru -NoNewWindow `
        -WorkingDirectory $mod `
        -ArgumentList '/c', "`"$Gradle`" clean build --console=plain -x test" `
        -RedirectStandardOutput $tmpOut -RedirectStandardError $tmpErr
    $code = $proc.ExitCode
    $out = @()
    if (Test-Path $tmpOut) { $out += Get-Content $tmpOut }
    if (Test-Path $tmpErr) { $out += Get-Content $tmpErr }
    ($out | Out-String) | Set-Content -Path (Join-Path $script:LogDir 'zxmm-gradle.log') -Encoding utf8
    if ($code -ne 0) {
        $tail = ($out | Select-Object -Last 15) -join "`n"
        throw "gradle build 失败（exit=$code）：`n$tail"
    }
    Ok ("gradle build 完成 {0:N0}s" -f $sw.Elapsed.TotalSeconds)
}

if (-not (Test-Path $jarSrc)) {
    $alt = @(Get-ChildItem (Join-Path $mod 'build\libs') -Filter '*.jar' -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*-sources*' })
    if ($alt.Count -eq 0) { throw "构建完成但找不到 jar：$jarSrc" }
    $jarSrc = $alt[0].FullName
    Warn "按版本命名的 jar 不存在，改用 $([IO.Path]::GetFileName($jarSrc))"
}

Copy-Item $jarSrc $jarOut -Force
$j = Get-Item $jarOut
Ok ("$jarName  {0:N1} MB" -f ($j.Length / 1MB))

# Fastout：模组可直接投 mods，附配置模板
$fastDir = Join-Path (Join-Path $script:FastRoot '6-模组 ZXMM') 'mods'
if (Test-Path $fastDir) { Remove-Item $fastDir -Recurse -Force }
New-Item -ItemType Directory -Path $fastDir -Force | Out-Null
Copy-Item $jarOut $fastDir -Force
$propTemplate = Join-Path $mod 'run\config\zxmm.properties'
if (Test-Path $propTemplate) {
    $cfgDir = Join-Path (Split-Path $fastDir -Parent) 'config'
    if (Test-Path $cfgDir) { Remove-Item $cfgDir -Recurse -Force }
    New-Item -ItemType Directory -Path $cfgDir -Force | Out-Null
    Copy-Item $propTemplate $cfgDir -Force
    Ok '配置模板 zxmm.properties 一并放出'
}

Add-Result 'ZXMM' 'any' $jarName $j.Length 0 '成功' 'NeoForge 模组'
Write-Sha256File -Dir $verOut
Write-ResultsTable -Title "ZXMM 打包结果（$($ver.Version)）"
Info "产物：$jarOut"
exit 0
