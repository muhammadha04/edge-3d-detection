@echo off
rem EgoStudy.bat - ego-motion fusion study on every recorded session (needs pc_hybrid_chair.jsonl per session).
rem Replays Hybrid with the current tracker and with --ego-fusion, scores both, and runs ego_motion_study.py.
rem Output: Data\eval_ego\report.md and the study printout below.
setlocal
cd /d "%~dp0"
set "BASH=bash"
if exist "%ProgramFiles%\Git\bin\bash.exe" set "BASH=%ProgramFiles%\Git\bin\bash.exe"
set "PY=python"
where python >nul 2>nul || set "PY=py -3"
for /d %%S in ("Data\QD3D\sessions\*") do (
  if exist "%%S\pc_hybrid_chair.jsonl" (
    echo == %%~nxS
    "%BASH%" Tools/offline/run_tests.sh replay "%%S" --detections pc_hybrid_chair.jsonl --out "%%S\replay_ego_base.jsonl"
    "%BASH%" Tools/offline/run_tests.sh replay "%%S" --detections pc_hybrid_chair.jsonl --ego-fusion --out "%%S\replay_ego_on.jsonl"
  )
)
%PY% Tools\annotation\evaluate.py Data\QD3D --detections replay_ego_base.jsonl --detections replay_ego_on.jsonl --out Data\eval_ego --no-plots
%PY% Tools\annotation\ego_motion_study.py Data\QD3D --replay replay_ego_base.jsonl
echo.
echo  Done: Data\eval_ego\report.md
pause
