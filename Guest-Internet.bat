@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Guest-Internet.ps1"
if errorlevel 1 pause
