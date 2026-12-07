@echo off
setlocal
set "ROOT=%~dp0"
if "%~1"=="" goto :usage
set "TARGET=%~1"
if /I "%TARGET%"=="doctor" goto :doctor
set "GAME=%~2"
if "%GAME%"=="" set "GAME=%ROOT%examples\android\ui-demo\Game.cyberproj"
where dotnet >nul 2>&1
if errorlevel 1 (
  echo [Cyber] dotnet SDK 10 is required.
  exit /b 1
)
echo [Cyber] Building compiler...
dotnet build "%ROOT%src\Cyber.Compiler\Cyber.Compiler.csproj" -c Release --nologo --verbosity quiet
if errorlevel 1 exit /b 1
echo [Cyber] Building platform CLI...
dotnet build "%ROOT%src\Cyber.Build\Cyber.Build.csproj" -c Release --nologo --verbosity quiet
if errorlevel 1 exit /b 1
call :ensure_cli
if errorlevel 1 exit /b 1
set "CYBERC_DLL=%ROOT%src\Cyber.Compiler\bin\Release\net10.0\cyberc.dll"
dotnet "%ROOT%src\Cyber.Build\bin\Release\net10.0\cyber.dll" build "%GAME%" --target "%TARGET%" %3 %4 %5 %6 %7 %8 %9
exit /b %errorlevel%
:doctor
dotnet build "%ROOT%src\Cyber.Build\Cyber.Build.csproj" -c Release --nologo --verbosity quiet
if errorlevel 1 exit /b 1
call :ensure_cli
if errorlevel 1 exit /b 1
if "%~2"=="" (
  dotnet "%ROOT%src\Cyber.Build\bin\Release\net10.0\cyber.dll" doctor
) else (
  dotnet "%ROOT%src\Cyber.Build\bin\Release\net10.0\cyber.dll" doctor "%~2"
)
exit /b %errorlevel%
:ensure_cli
call :check_cli
if not errorlevel 1 exit /b 0
echo [Cyber] Stale platform CLI detected. Rebuilding...
dotnet build "%ROOT%src\Cyber.Build\Cyber.Build.csproj" -c Release -t:Rebuild --nologo --verbosity quiet
if errorlevel 1 exit /b 1
call :check_cli
if errorlevel 1 (
  echo error: Cyber.Build binary does not match the Android bridge fix.
  echo Verify the patch was applied to: %ROOT%
  exit /b 1
)
exit /b 0
:check_cli
set "CLI=%ROOT%src\Cyber.Build\bin\Release\net10.0\cyber.dll"
if not exist "%CLI%" exit /b 1
set "CLI_OK="
for /f "delims=" %%V in ('dotnet "%CLI%" --build-id 2^>nul') do if "%%V"=="AndroidBridgeVerified-20261025.2" set "CLI_OK=1"
if not defined CLI_OK exit /b 1
exit /b 0
:usage
echo Usage: BUILD-MOBILE.cmd doctor [game.cyberproj]
echo        BUILD-MOBILE.cmd android-arm64 [game.cyberproj] [--verbose]
echo        BUILD-MOBILE.cmd windows-x64 [game.cyberproj]
echo iOS builds require macOS + Xcode: see docs\PLATFORMS.md
exit /b 2
