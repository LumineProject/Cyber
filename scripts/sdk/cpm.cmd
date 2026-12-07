@echo off
setlocal
set "CYBER_SDK_TOOL=cyberc"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Invoke-Cyber.ps1" package %*
exit /b %ERRORLEVEL%
