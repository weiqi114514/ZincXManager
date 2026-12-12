param(
    [string]$SiteRoot = 'E:\report\ZincXManager\ZXMWeb',
    [string]$OutDir = 'E:\report\ZincXManager\publish'
)

$ErrorActionPreference = 'Stop'
try {
    if (-not (Test-Path -LiteralPath (Join-Path $SiteRoot 'arch\index.html') -PathType Leaf)) {
        Write-Error 'Missing arch/index.html.'
        exit 1
    }
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    $archiveName = 'arch-deploy-{0}.tar.gz' -f (Get-Date -Format 'yyyyMMdd-HHmmss')
    $archivePath = Join-Path (Resolve-Path -LiteralPath $OutDir).Path $archiveName
    & tar.exe -czf $archivePath -C $SiteRoot arch
    if ($LASTEXITCODE -ne 0) {
        Write-Error "tar.exe failed with exit code $LASTEXITCODE."
        exit 1
    }
    $hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$archivePath.sha256", "$hash  $archiveName`n", [Text.UTF8Encoding]::new($false))
    $size = (Get-Item -LiteralPath $archivePath).Length
    $fileCount = (Get-ChildItem -LiteralPath (Join-Path $SiteRoot 'arch') -Recurse -File).Count
    Write-Output "PACK=$archivePath SIZE=$size SHA256=$hash FILES=$fileCount"
    exit 0
}
catch {
    Write-Error -Message $_.Exception.Message -ErrorAction Continue
    exit 1
}
