@echo off
cd /d "%~dp0"
taskkill /im CameraPopup.exe /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v CameraPopup /f >nul 2>&1
del token.dat updates-off startup-off position.json selftest*.png CameraPopup.exe CameraPopup.old.exe CameraPopup.new.exe popup.log popup.log.old player*.log build.log 2>nul
winget uninstall -e --id mpv-player.mpv-CI.MSVC
echo Camera Popup is removed. You can delete this folder.
pause
