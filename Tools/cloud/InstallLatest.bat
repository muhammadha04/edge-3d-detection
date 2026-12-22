@echo off
rem Laptop side: downloads the newest QuestDetect3D APK from GitHub releases and installs it on the Quest (USB,
rem developer mode on). Needs only Windows 10/11 (curl + PowerShell). adb: PATH, Meta Quest Developer Hub, Unity,
rem or a private copy of Google's platform-tools downloaded next to this script on first use.
setlocal
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference='Stop';" ^
  "$r = Invoke-RestMethod 'https://api.github.com/repos/muhammadha04/edge-3d-detection/releases?per_page=1';" ^
  "$rel = $r[0]; $a = $rel.assets | Where-Object { $_.name -like '*.apk' } | Select-Object -First 1;" ^
  "if (-not $a) { throw 'no APK in the newest release' };" ^
  "Write-Host ('  release: ' + $rel.name); Write-Host ('  file:    ' + $a.name + '  (' + [math]::Round($a.size/1MB) + ' MB)');" ^
  "Invoke-WebRequest $a.browser_download_url -OutFile 'QuestDetect3D.apk';" ^
  "Set-Content -Path 'release.txt' -Value ($rel.name + [Environment]::NewLine + $rel.body)"
if errorlevel 1 (echo  Download failed. & pause & exit /b 1)
set "ADB="
where adb >nul 2>nul && set "ADB=adb"
if not defined ADB if exist "%ProgramFiles%\Meta Quest Developer Hub\resources\bin\adb.exe" set "ADB=%ProgramFiles%\Meta Quest Developer Hub\resources\bin\adb.exe"
if not defined ADB if exist "%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe" set "ADB=%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe"
if not defined ADB if exist "%~dp0platform-tools\adb.exe" set "ADB=%~dp0platform-tools\adb.exe"
if not defined ADB (
  echo  adb not found - downloading Google platform-tools next to this script
  powershell -NoProfile -Command "Invoke-WebRequest https://dl.google.com/android/repository/platform-tools-latest-windows.zip -OutFile pt.zip; Expand-Archive pt.zip -DestinationPath . -Force; Remove-Item pt.zip"
  set "ADB=%~dp0platform-tools\adb.exe"
)
"%ADB%" get-state 1>nul 2>nul
if errorlevel 1 (echo  Quest not connected over USB ^(or USB debugging not allowed in the headset^). APK saved as QuestDetect3D.apk. & pause & exit /b 1)
echo  Installing...
"%ADB%" install -r -g QuestDetect3D.apk
"%ADB%" shell am start -n com.amplilab.questdetect3d/com.unity3d.player.UnityPlayerGameActivity
echo  Done. Release notes: release.txt
pause
