@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Collect-Logs.ps1"
pause
