@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Guest-LAN.ps1"
if errorlevel 1 pause
