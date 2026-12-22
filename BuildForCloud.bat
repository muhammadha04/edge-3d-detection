@echo off
rem Builds the APK (no headset needed) and cuts it into 10 MB parts in Builds\upload\ so Claude can pick them up
rem and publish them as a GitHub release. Status in Builds\cloud_status.txt: BUILDING -> READY or BUILD_FAILED.
setlocal
cd /d "%~dp0"
set "UNITY=C:\Program Files\Unity\Hub\Editor\6000.2.13f1\Editor\Unity.exe"
if not exist Builds mkdir Builds
echo BUILDING> Builds\cloud_status.txt
echo  QuestDetect3D - build for the cloud (log: Builds\build.log)
"%UNITY%" -batchmode -nographics -projectPath "%~dp0." -buildTarget Android -executeMethod QuestDetect3D.EditorTools.BuildScript.BuildAndroid -logFile "%~dp0Builds\build.log"
if errorlevel 1 goto failed
if not exist Builds\QuestDetect3D.apk goto failed
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Tools\cloud\split_apk.ps1" -Apk "%~dp0Builds\QuestDetect3D.apk" -OutDir "%~dp0Builds\upload"
if errorlevel 1 goto failed
echo READY> Builds\cloud_status.txt
echo  Done: Builds\upload
if not "%1"=="nopause" pause
exit /b 0
:failed
echo BUILD_FAILED> Builds\cloud_status.txt
echo  BUILD FAILED - see Builds\build.log
if not "%1"=="nopause" pause
exit /b 1
