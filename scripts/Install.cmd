@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-OBS-Clip-Manager.ps1"
if errorlevel 1 pause
