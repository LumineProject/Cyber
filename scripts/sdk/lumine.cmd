@echo off
setlocal
set "CYBER_SDK_TOOL=lumine"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Invoke-Cyber.ps1" %*
exit /b %ERRORLEVEL%
