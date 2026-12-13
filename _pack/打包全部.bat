@echo off
rem ZXM pack all: zip matrix -> MSI -> ZXMM jar. Extra args go to _pack-zip.ps1.
setlocal
cd /d "%~dp0"

pwsh -NoProfile -File .\_pack-zip.ps1 %*
if errorlevel 1 goto fail

pwsh -NoProfile -File .\_pack-msi.ps1
if errorlevel 1 goto fail

pwsh -NoProfile -File .\_pack-zxmm.ps1
if errorlevel 1 goto fail

echo.
echo ALL PACK OK
exit /b 0

:fail
echo.
echo PACK FAILED - see output above
exit /b 1
