@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Launch-Coop.ps1" -Guest
if errorlevel 1 pause
