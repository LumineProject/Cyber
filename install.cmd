@echo off
setlocal EnableExtensions

rem Drop this file into the LumineRuntime root next to LumineRuntime.slnx.
for %%I in ("%~dp0.") do set "CYBER_PROJECT_ROOT=%%~fI"
set "CYBER_INSTALL_VERSION="
set "CYBER_INSTALL_FLAGS="
set "CYBER_LAUNCHER=%CYBER_PROJECT_ROOT%\scripts\sdk\Invoke-CyberInstall.ps1"

:parse
if "%~1"=="" goto run
if /I "%~1"=="--user" (
	set "CYBER_INSTALL_FLAGS=%CYBER_INSTALL_FLAGS% -User"
	shift
	goto parse
)
if /I "%~1"=="--replace" (
	set "CYBER_INSTALL_FLAGS=%CYBER_INSTALL_FLAGS% -Replace"
	shift
	goto parse
)
if /I "%~1"=="--no-build" (
	set "CYBER_INSTALL_FLAGS=%CYBER_INSTALL_FLAGS% -NoBuild"
	shift
	goto parse
)
if /I "%~1"=="--version" goto read_version
goto usage

:read_version
shift
if "%~1"=="" goto usage
set "CYBER_INSTALL_VERSION=%~1"
shift
goto parse

:run
if not exist "%CYBER_LAUNCHER%" (
	echo ERROR: Missing %CYBER_LAUNCHER%
	endlocal & exit /b 1
)

if defined CYBER_INSTALL_VERSION (
	powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%CYBER_LAUNCHER%" -ProjectRoot "%CYBER_PROJECT_ROOT%" -Version "%CYBER_INSTALL_VERSION%" %CYBER_INSTALL_FLAGS%
) else (
	powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%CYBER_LAUNCHER%" -ProjectRoot "%CYBER_PROJECT_ROOT%" %CYBER_INSTALL_FLAGS%
)
set "CYBER_INSTALL_EXIT=%ERRORLEVEL%"
if not "%CYBER_INSTALL_EXIT%"=="0" echo Cyber SDK installation failed with exit code %CYBER_INSTALL_EXIT%.
endlocal & exit /b %CYBER_INSTALL_EXIT%

:usage
echo Usage: install.cmd [--user] [--replace] [--no-build] [--version VERSION]
echo   default    Install for all users into Program Files (requests UAC)
echo   --user     Install just for current user into LOCALAPPDATA\Cyber
echo   --replace  Replace the same SDK version if already installed
echo   --no-build Reuse compiled binaries and standard library
endlocal & exit /b 2
