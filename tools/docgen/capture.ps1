# 截当前 ego 浏览器窗口（chrome.exe）。CDP 截图超时，改用 GDI 抓窗口。
# 用法: pwsh -File capture.ps1 -Out E:\...\x.png [-Title '架构技术文档']
param(
  [Parameter(Mandatory = $true)][string]$Out,
  [string]$Title = '架构技术文档',
  [switch]$KeepMinimized
)

Add-Type -AssemblyName System.Drawing
if (-not ('W32' -as [type])) {
  Add-Type @'
using System;
using System.Runtime.InteropServices;
public class W32 {
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
'@
}

$proc = Get-Process chrome -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -like "*$Title*" } | Select-Object -First 1
if (-not $proc) { Write-Error "没找到标题含 '$Title' 的 chrome 窗口"; exit 1 }
$h = $proc.MainWindowHandle
Write-Output "窗口: $($proc.MainWindowTitle)  hwnd=$h"

[void][W32]::ShowWindow($h, 9)      # SW_RESTORE
Start-Sleep -Milliseconds 700
[void][W32]::SetForegroundWindow($h)
Start-Sleep -Milliseconds 400

$r = New-Object W32+RECT
[void][W32]::GetWindowRect($h, [ref]$r)
$w = $r.Right - $r.Left
$hh = $r.Bottom - $r.Top
Write-Output "尺寸: ${w}x${hh} 位置: $($r.Left),$($r.Top)"

$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size $w, $hh))
$dir = Split-Path -Parent $Out
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
Write-Output "已存: $Out  ($((Get-Item $Out).Length) B)"