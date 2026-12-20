@echo off
rem PackSessions.bat - bundles every recorded session that has depth into 9 MB parts (Data\QD3D\packs\) so Claude
rem can copy them to its workspace for offline replays. Read-only on the sessions; delete the packs folder afterwards.
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Tools\pack_sessions.ps1"
echo.
echo  Done. Tell Claude.
pause
