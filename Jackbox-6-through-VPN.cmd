@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0deploy\Start-Jackbox.ps1" -Pack 6
if errorlevel 1 pause
