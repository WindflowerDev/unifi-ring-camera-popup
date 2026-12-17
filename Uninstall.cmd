@echo off
setlocal
title Remove Camera Popup
set "HERE=%~dp0"
set "HERE=%HERE:~0,-1%"

echo This removes Camera Popup from:
echo   %HERE%
echo.
set /p "OK=Remove it? Type Y and press Enter: "
if /i not "%OK%"=="Y" exit /b 0

echo Closing it...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-Process CameraPopup -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -ieq (Join-Path $env:HERE 'CameraPopup.exe')) } | Stop-Process -Force; Start-Sleep -Milliseconds 800"

rem Start with Windows and the Start menu entry, only if they belong to this copy
powershell -NoProfile -ExecutionPolicy Bypass -Command "$k = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'; $v = (Get-ItemProperty $k -Name CameraPopup -ErrorAction SilentlyContinue).CameraPopup; if ($v -and ($v.Trim([char]34) -ieq (Join-Path $env:HERE 'CameraPopup.exe'))) { Remove-ItemProperty $k -Name CameraPopup; Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run' -Name CameraPopup -ErrorAction SilentlyContinue }; $l = Join-Path ([Environment]::GetFolderPath('Programs')) 'Camera Popup.lnk'; if (Test-Path $l) { $t = (New-Object -ComObject WScript.Shell).CreateShortcut($l).TargetPath; if ($t -ieq (Join-Path $env:HERE 'CameraPopup.exe')) { Remove-Item $l } }"

echo Removing its files, your encrypted token and key, and its logs...
cd /d "%HERE%"
del /q CameraPopup.exe token.dat unifi-key.dat position.json settings.json.tmp popup.log popup.log.old player-*.log startup-off README.md LICENSE 2>nul
if exist ui rmdir /s /q ui
if exist WebView2 rmdir /s /q WebView2
echo.

echo Your camera settings are kept ^(settings.json, and cameras.json from older versions^) in case you install it again.
echo Delete this folder if you won't.
echo Also delete the token in Home Assistant (your name, then Security) if nothing else uses it.
echo.
set /p "MPVQ=Also remove the mpv video player? Other programs may use it. Type Y and press Enter, or just Enter to keep it: "
if /i "%MPVQ%"=="Y" winget uninstall -e --id mpv-player.mpv-CI.MSVC
echo.
echo Camera Popup is removed.
pause
rem Deletes this file last
(goto) 2>nul & del "%~f0"
