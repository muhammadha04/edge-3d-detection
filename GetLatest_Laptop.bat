@echo off
rem GetLatest_Laptop.bat - put this file in any folder on the laptop and double-click it.
rem  * In a folder that is already the project (has .git): updates it to the newest GitHub version.
rem  * Anywhere else: downloads the project into a sub-folder "edge-3d-detection" (or updates that one).
rem Your own uncommitted changes are kept in "git stash" (git stash list / git stash pop), never deleted.
rem Without git installed it downloads the branch as a zip instead.
rem Gets: app code, the new pose model (pose26DIM_s0), the 3 chair 3D models (in the app + Models3D\ .glb/.obj).
setlocal EnableDelayedExpansion
cd /d "%~dp0"
set "URL=https://github.com/muhammadha04/edge-3d-detection"
set "BRANCH=ego-fusion"
if exist ".git" (set "DEST=%~dp0") else (set "DEST=%~dp0edge-3d-detection\")
echo.
echo  Project folder: %DEST%
where git >nul 2>nul || goto zip

if exist "%DEST%.git" goto update
echo  Downloading (git clone) ...
git clone -b %BRANCH% "%URL%.git" "%DEST%." || goto fail
goto check

:update
cd /d "%DEST%"
echo  Updating (git fetch) ...
git fetch "%URL%.git" %BRANCH% || goto fail
git status --porcelain > "%TEMP%\qd3d_status.txt"
for %%A in ("%TEMP%\qd3d_status.txt") do if %%~zA gtr 0 (
  echo  Local changes found - saving them with git stash
  git stash push -u -m "GetLatest_Laptop %DATE% %TIME%"
)
git checkout -B %BRANCH% FETCH_HEAD || goto fail
goto check

:zip
echo  git not found - downloading the branch as a zip ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; $z=Join-Path $env:TEMP 'qd3d_latest.zip'; $x=Join-Path $env:TEMP 'qd3d_latest'; Invoke-WebRequest '%URL%/archive/refs/heads/%BRANCH%.zip' -OutFile $z; if(Test-Path $x){Remove-Item $x -Recurse -Force}; Expand-Archive $z $x; $src=(Get-ChildItem $x)[0].FullName; New-Item -ItemType Directory -Force '%DEST%' | Out-Null; robocopy $src '%DEST%' /E /NFL /NDL /NJH /NJS | Out-Null; exit 0" || goto fail

:check
cd /d "%DEST%"
echo.
echo  Checking the new files:
set "OK=1"
for %%F in (
  "Assets\QuestDetect3D\Models\yolo26n_pose_320_chairs.onnx"
  "Assets\QuestDetect3D\Resources\LobbyArmchair.bytes"
  "Assets\QuestDetect3D\Resources\LobbyChair.bytes"
  "Assets\QuestDetect3D\Resources\MastersroomChair.bytes"
  "Models3D\lobby_armchair.glb"
  "Models3D\lobby_green_seat_black_back.glb"
  "Models3D\mastersroom_swivel_chair.glb"
) do (
  if exist %%F (echo    ok       %%~F) else (echo    MISSING  %%~F & set "OK=0")
)
where git >nul 2>nul && (echo. & echo  Version: & git log -1 --format="   %%h  %%ad  %%s" --date=short)
if "!OK!"=="0" goto fail
echo.
set "UNITY=C:\Program Files\Unity\Hub\Editor\6000.2.13f1\Editor\Unity.exe"
if not exist "%UNITY%" (
  echo  Unity 6000.2.13f1 not found at the standard place. Install it with Android Build Support,
  echo  or edit the UNITY= and ADB= lines at the top of BuildAndDeploy.bat, then run BuildAndDeploy.bat.
  goto done
)
choice /C YN /M " Build the app and install it on the Quest now (Quest on USB)"
if errorlevel 2 goto done
call "%DEST%BuildAndDeploy.bat"
goto done

:fail
echo.
echo  Something went wrong - see the messages above.
:done
echo.
pause
