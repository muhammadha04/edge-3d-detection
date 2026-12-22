@echo off
rem One-time setup: starts BuildWatcher.bat (minimised) every time you log in to this PC, and starts it now.
rem Undo: delete "QuestDetect3D build watcher.lnk" from shell:startup.
setlocal
set "LNK=%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\QuestDetect3D build watcher.lnk"
powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut($env:LNK); $s.TargetPath='%~dp0BuildWatcher.bat'; $s.WorkingDirectory='%~dp0'; $s.WindowStyle=7; $s.Save()"
echo  Added to startup: %LNK%
start "QuestDetect3D build watcher" /min "%~dp0BuildWatcher.bat"
echo  Watcher started (minimised window). Leave this PC logged in; a locked screen is fine.
pause
