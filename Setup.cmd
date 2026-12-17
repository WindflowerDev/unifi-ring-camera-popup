@echo off
setlocal
title Camera Popup setup
cd /d "%~dp0"

rem Installs Camera Popup for this Windows user. No administrator rights needed.
rem   Setup.cmd               installs to %LOCALAPPDATA%\Programs\CameraPopup and starts it with Windows
rem   Setup.cmd "C:\Folder"   installs to that folder instead, and leaves Windows start-up alone

if not exist "%~dp0CameraPopup.exe" goto nofiles
if not exist "%~dp0ui\settings.html" goto nofiles

set "TARGET=%LOCALAPPDATA%\Programs\CameraPopup"
set "CUSTOM="
if not "%~1"=="" (
  set "TARGET=%~f1"
  set "CUSTOM=1"
)

echo Installing Camera Popup to:
echo   %TARGET%
echo.

echo [1/4] Closing Camera Popup if it's running from there...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-Process CameraPopup -ErrorAction SilentlyContinue | Where-Object { $_.Path -and ($_.Path -ieq (Join-Path $env:TARGET 'CameraPopup.exe')) } | Stop-Process -Force; Start-Sleep -Milliseconds 800"
echo.

echo [2/4] Copying files...
if not exist "%TARGET%" mkdir "%TARGET%"
if /i "%~dp0"=="%TARGET%\" goto copied
copy /y "%~dp0CameraPopup.exe" "%TARGET%\" >nul || goto failed
robocopy "%~dp0ui" "%TARGET%\ui" /mir /njh /njs /nfl /ndl /np >nul
if errorlevel 8 goto failed
for %%f in (Uninstall.cmd README.md LICENSE) do if exist "%~dp0%%f" copy /y "%~dp0%%f" "%TARGET%\" >nul
:copied
rem Files from version 1.1 that this version doesn't use. cameras.json and token.dat are kept: they're read on first start.
for %%f in (CameraPopup.cs CameraPopup.old.exe CameraPopup.new.exe build.log updates-off cameras.example.json player.log) do if exist "%TARGET%\%%f" del /q "%TARGET%\%%f"
if exist "%TARGET%\selftest*.png" del /q "%TARGET%\selftest*.png"
echo.

echo [3/4] Checking for the mpv video player (used for UniFi and direct camera video)...
set "MPV="
for /d %%d in ("%LOCALAPPDATA%\Microsoft\WinGet\Packages\mpv-player.mpv*") do set "MPV=1"
if defined CAMERAPOPUP_MPV set "MPV=1"
if defined MPV (
  echo   Already installed.
) else (
  echo   Installing it with winget. Video through Home Assistant works without it.
  winget install -e --id mpv-player.mpv-CI.MSVC --source winget --accept-package-agreements
)
echo.

echo [4/4] Starting Camera Popup...
if defined CUSTOM goto start
reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v CameraPopup /t REG_SZ /d "\"%TARGET%\CameraPopup.exe\"" /f >nul
powershell -NoProfile -ExecutionPolicy Bypass -Command "$l = Join-Path ([Environment]::GetFolderPath('Programs')) 'Camera Popup.lnk'; $s = (New-Object -ComObject WScript.Shell).CreateShortcut($l); $s.TargetPath = Join-Path $env:TARGET 'CameraPopup.exe'; $s.WorkingDirectory = $env:TARGET; $s.Arguments = '--settings'; $s.IconLocation = (Join-Path $env:TARGET 'CameraPopup.exe') + ',0'; $s.Description = 'Camera Popup settings'; $s.Save()"
:start
start "" "%TARGET%\CameraPopup.exe"
echo.
echo Done. Camera Popup lives near the clock. If you don't see its icon, look behind the ^^ arrow.
echo On a new install it opens Settings, so you can connect Home Assistant and choose cameras.
echo If you had version 1.1, your cameras and token carry over.
if not defined CUSTOM echo You'll also find "Camera Popup" in the Start menu.
pause
exit /b 0

:nofiles
echo CameraPopup.exe and the ui folder must be next to this file.
echo Download the zip from the Releases page on GitHub, unzip it, and run Setup.cmd from there.
pause
exit /b 1

:failed
echo Copying failed. Close Camera Popup if it's open, then run Setup.cmd again.
pause
exit /b 1
