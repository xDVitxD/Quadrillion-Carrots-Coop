@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Launch-Coop.ps1"
if errorlevel 1 pause
