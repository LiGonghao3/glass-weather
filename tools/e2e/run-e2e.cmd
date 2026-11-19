@echo off
rem Double-click to run the end-to-end interaction test (minimizes all windows and moves the mouse for ~3 minutes).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0e2e.ps1" %*
echo.
pause
