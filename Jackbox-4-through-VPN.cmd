@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0deploy\Start-Jackbox4.ps1"
if errorlevel 1 pause
