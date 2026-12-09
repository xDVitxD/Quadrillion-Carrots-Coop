@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Host-Internet.ps1"
if errorlevel 1 pause
