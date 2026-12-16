@echo off
setlocal
title Camera Popup setup
cd /d "%~dp0"
if not exist cameras.json goto nosettings
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

echo [1/3] Installing the mpv video player...
winget install -e --id mpv-player.mpv-CI.MSVC --version 0.41.0 --source winget
echo.

echo [2/3] Building Camera Popup...
taskkill /im CameraPopup.exe /f >nul 2>&1
if not exist "%CSC%" goto nocsc
"%CSC%" /nologo /target:winexe /platform:anycpu /out:CameraPopup.exe /r:System.Windows.Forms.dll,System.Drawing.dll,System.Web.Extensions.dll,System.Security.dll CameraPopup.cs > build.log 2>&1
if errorlevel 1 goto failed
echo.

echo [3/3] Starting it, and setting it to start when you sign in...
reg add "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v CameraPopup /t REG_SZ /d "\"%~dp0CameraPopup.exe\"" /f >nul
start "" "%~dp0CameraPopup.exe"
echo.
echo Done. Paste your Home Assistant token in the window that opens.
echo Then right-click the Camera Popup icon near the clock and choose a Test.
pause
exit /b 0

:nosettings
echo First copy cameras.example.json to cameras.json and fill in your own cameras.
echo README.md explains each setting.
pause
exit /b 1

:nocsc
echo The C# compiler that comes with Windows was not found at %CSC%
pause
exit /b 1

:failed
type build.log
echo The build failed. The details are in build.log.
pause
exit /b 1
