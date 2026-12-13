#Requires -Version 7.0
<#
ZXM MSI 打包：ZXMC 的 win-x64 安装包（WiX 5）。
产物落 _pack\out\<版本>\ZincXManagerClient-<版本>-x64.msi。

示例：
  pwsh -File _pack-msi.ps1
  pwsh -File _pack-msi.ps1 -Reuse      # 复用 _pack\.work\publish\ZXMC-win-x64，不重新 publish
#>
param(
    [string]$Version,
    [switch]$Reuse,
    [string]$Readme,          # 说明.txt 路径，给 MSI 的说明页用
    [switch]$AllowVersionDrift,
    [string]$OutRoot,      # 产物目录，默认 <脚本目录>\out
    [string]$WorkRoot      # 中间物目录，默认 <脚本目录>\.work
)

. (Join-Path $PSScriptRoot '_pack-common.ps1')
if ($OutRoot -or $WorkRoot) { Set-PackRoots -OutRoot $OutRoot -WorkRoot $WorkRoot }

# MSI 的 ProductVersion 只认 主.次.三，且三段都有上限：三 = 小版本*100 + 修复字母序号(a=1)
function ConvertTo-MsiVersion([string]$v) {
    if ($v -notmatch '^[a-z]?(\d+)\.(\d+)\.(\d+)([a-z]?)$') { throw "版本号 $v 不符合 [类型]大.中.小[极小]" }
    $major = [int]$Matches[1]; $minor = [int]$Matches[2]; $patch = [int]$Matches[3]
    $fix = if ($Matches[4]) { [int][char]$Matches[4] - [int][char]'a' + 1 } else { 0 }
    $third = $patch * 100 + $fix
    if ($major -gt 255 -or $minor -gt 255 -or $third -gt 65535) {
        throw "版本号 $v 换算成 MSI（$major.$minor.$third）超过分段上限 255.255.65535"
    }
    return "$major.$minor.$third"
}

Step '前置检查'
Assert-Toolchain
Assert-DotnetIdle
$ver = Resolve-ZxmVersion -Override $Version
Info "版本 $($ver.Version)　MSI 版本 $(ConvertTo-MsiVersion $ver.Version)"
if ($ver.Drift.Count -gt 0) {
    $msg = '版本号不一致：' + ($ver.Drift -join '，')
    if (-not $AllowVersionDrift) { throw $msg + '；先统一或加 -AllowVersionDrift' }
    Warn $msg
}

$wix = Get-Command wix -ErrorAction SilentlyContinue
if (-not $wix) { throw '找不到 wix（WiX Toolset 5），PATH 里没有 wix.exe' }
Info "wix $(& wix --version 2>$null)"

$wxs = Join-Path $script:RepoRoot 'installer\zxmc.wxs'
if (-not (Test-Path $wxs)) { throw "找不到 WiX 定义：$wxs" }
$icon = Join-Path $script:RepoRoot 'assets\zxm.ico'
if (-not (Test-Path $icon)) { throw "找不到图标：$icon" }

$verOut = Join-Path $script:OutRoot $ver.Version
if (-not (Test-Path $verOut)) { New-Item -ItemType Directory -Path $verOut -Force | Out-Null }
$msiName = "ZincXManagerClient-$($ver.Version)-x64.msi"
$msiPath = Join-Path $verOut $msiName

Step '1/3 准备 ZXMC win-x64 发布物'
$pubDir = Join-Path $script:WorkRoot 'publish\ZXMC-win-x64'
if ($Reuse -and (Test-Path $pubDir)) {
    Ok "复用已有发布物 $pubDir"
} else {
    # 与 zip 的 ZXMC win-x64-portable 同源：AOT 单文件，MSI 里装的必须是同一份主程序
    $r = Invoke-ZxmPublish -Project (Join-Path $script:RepoRoot 'ZincXManagerClient\ZincXManagerClient.csproj') `
            -Rid 'win-x64' -OutDir $pubDir -Props @{ PublishAot = 'true' } -Label 'ZXMC-win-x64'
    if (-not $r.Ok) { throw "ZXMC win-x64 发布失败（exit=$($r.Code)）：$($r.Tail)" }
    Ok 'publish 完成'
}

# 单独跑 MSI 时发布目录里没有更新日志，补一份（内容与 zip 里的同源）
$ul = Join-Path $pubDir 'UpdateLog.MD'
if (-not (Test-Path $ul)) {
    [IO.File]::WriteAllText($ul, (Get-ChangelogSection $ver.Version), (New-Object System.Text.UTF8Encoding($false)))
    Ok 'UpdateLog.MD 已补'
}

# MSI 只装「绿色包」那 5 件：主程序 + 三个原生库 + 更新日志
$stage = Join-Path $script:WorkRoot 'stage\msi'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$need = @('ZincXManagerClient.exe', 'libSkiaSharp.dll', 'av_libglesv2.dll', 'libHarfBuzzSharp.dll', 'UpdateLog.MD')
$missing = @()
foreach ($f in $need) {
    $src = Join-Path $pubDir $f
    if (Test-Path $src) { Copy-Item $src $stage -Force } else { $missing += $f }
}
if ($missing.Count -gt 0) { throw "发布目录缺文件：$($missing -join ', ')（MSI 无法生成）" }
Ok "暂存 $($need.Count) 个文件"

$wixArgs = @('build', $wxs, '-o', $msiPath, '-ext', 'WixToolset.UI.wixext',
             '-d', "Version=$(ConvertTo-MsiVersion $ver.Version)",
             '-d', "StageDir=$stage",
             '-d', "IconPath=$icon")
if ($Readme) {
    if (-not (Test-Path $Readme)) { throw "找不到说明文件：$Readme" }
    Copy-Item $Readme (Join-Path $stage '说明.txt') -Force
    $wixArgs += @('-d', 'ReadmeExists=1')
    Ok '说明.txt 已并入 MSI'
}

Step '2/3 生成 MSI'
if (Test-Path $msiPath) { Remove-Item $msiPath -Force }
$log = Join-Path $script:LogDir 'msi.log'
$out = & wix @wixArgs 2>&1
$code = $LASTEXITCODE
($out | Out-String) | Set-Content -Path $log -Encoding utf8
if ($code -ne 0 -or -not (Test-Path $msiPath)) {
    $tail = ($out | Select-Object -Last 15) -join "`n"
    Write-ResultsTable -Title 'MSI 结果'
    throw "wix build 失败（exit=$code）：`n$tail"
}
# wix 会把调试符号库写在 msi 旁边（out 目录），不进产物
Get-ChildItem $verOut -Filter '*.wixpdb' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem $stage -Filter '*.wixpdb' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
$msi = Get-Item $msiPath
Ok ("$msiName  {0:N1} MB" -f ($msi.Length / 1MB))

Step '3/3 校验 MSI 可解包'
$extractDir = Join-Path $script:WorkRoot 'stage\msi-verify'
if (Test-Path $extractDir) { Remove-Item $extractDir -Recurse -Force }
New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
$eout = & msiexec /a $msiPath /qn TARGETDIR=$extractDir 2>&1
# msiexec 立刻返回，真正解包在 msiserver 服务里跑，固定 sleep 会误判「解出 1 个文件」。
# 轮询到文件数稳定或超过期望数为止。
$expected = 5
$extracted = @()
$lastCount = -1
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep -Milliseconds 500
    $extracted = @(Get-ChildItem $extractDir -Recurse -File)
    if ($extracted.Count -ge $expected) { break }
    if ($extracted.Count -eq $lastCount -and $i -ge 6) { break }
    $lastCount = $extracted.Count
}

$verifyFail = $null
if ($extracted.Count -lt $expected) {
    $verifyFail = "msiexec /a 只解出 $($extracted.Count) 个文件（期望 $expected）"
} else {
    $exe = $extracted | Where-Object { $_.Name -like '*.exe' } | Select-Object -First 1
    if ($exe -and $exe.Length -lt 20MB) {
        # AOT 单文件 ZXMC 约 28 MB；掉到 20 MB 以下多半是 PublishAot 没生效
        $verifyFail = "解出的 $($exe.Name) 只有 $([Math]::Round($exe.Length/1MB,1)) MB，不是 AOT 单文件"
    }
}

if ($verifyFail) {
    Warn $verifyFail
    Add-Result 'ZXMC' 'win-x64' $msiName $msi.Length 0 '校验失败' $verifyFail
} else {
    Ok "msiexec /a 解出 $($extracted.Count) 个文件：$((($extracted | Select-Object -Expand Name) -join ', '))"
    Add-Result 'ZXMC' 'win-x64' $msiName $msi.Length 0 '成功' 'MSI 安装包（已解包校验）'
}
Write-Sha256File -Dir $verOut
Write-ResultsTable -Title "MSI 打包结果（$($ver.Version)）"
Info "产物：$msiPath"
$left = @(Get-Process dotnet -ErrorAction SilentlyContinue).Count
if ($left -gt 0) { Warn "结束时仍有 $left 个 dotnet 进程，未自动结束" }
exit 0
