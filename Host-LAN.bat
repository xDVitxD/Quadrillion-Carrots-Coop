@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Host-LAN.ps1"
if errorlevel 1 pause
