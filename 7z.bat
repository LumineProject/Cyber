@echo off
setlocal EnableExtensions DisableDelayedExpansion

rem Source archive for LumineRuntime / Cyber SDK (public repository).
rem Run from any working directory; place this file in the repository root.

set "SEVENZIP=%ProgramFiles%\7-Zip\7z.exe"
if exist "%SEVENZIP%" goto found
set "SEVENZIP=%ProgramFiles(x86)%\7-Zip\7z.exe"
if exist "%SEVENZIP%" goto found
where /q 7z.exe
if errorlevel 1 (
	echo [ERROR] 7-Zip not found. Install 7-Zip or add 7z.exe to PATH.
	exit /b 1
)
set "SEVENZIP=7z.exe"

:found
pushd "%~dp0" || exit /b 1
if not exist "Directory.Build.props" goto invalid_root
if not exist "LumineRuntime.slnx" goto invalid_root
if not exist "scripts\release.py" goto invalid_root

set "ARCHIVE=LumineRuntime.zip"
:temp_name
set "STAGING=LumineRuntime-archive-%RANDOM%-%RANDOM%.zip"
if exist "%STAGING%" goto temp_name

echo [PACK] Creating a clean source archive...
"%SEVENZIP%" a -tzip -mx=9 -mmt=on "%STAGING%" ".\*" ^
	-xr!.git -xr!.vs -xr!.idea ^
	-xr!bin -xr!obj -xr!node_modules ^
	-xr!__pycache__ -xr!.pytest_cache -xr!.gradle ^
	-x!artifacts -x!release-assets -x!stdlib\compiled ^
	-x!doc-html -x!backups -xr!StandardLibraryCompiled ^
	-x!CyberDiagnostics-* ^
	-xr!*.zip -xr!*.7z -xr!*.tar.gz -xr!*.zip.sha256 ^
	-xr!*.pyc -xr!*.log -xr!*.tmp -xr!*.user -xr!*.suo ^
	-xr!.DS_Store -xr!local.properties -xr!.cpm-write.lock ^
	-xr!.env -xr!.env.* ^
	-xr!*.pfx -xr!*.p12 -xr!*.keystore -xr!*.jks ^
	-xr!*.apk -xr!*.aab -xr!*.ipa -xr!*.xcarchive -xr!*.app
if errorlevel 1 goto failed

echo [TEST] Checking archive integrity...
"%SEVENZIP%" t "%STAGING%"
if errorlevel 1 goto failed

rem Replace the previous archive only after the new archive passes testing.
move /y "%STAGING%" "%ARCHIVE%" >nul
if errorlevel 1 goto failed

echo [OK] %CD%\%ARCHIVE%
popd
exit /b 0

:invalid_root
echo [ERROR] Place 7z.bat in the LumineRuntime repository root.
popd
exit /b 1

:failed
if exist "%STAGING%" del /q "%STAGING%"
echo [ERROR] Archive creation or verification failed.
popd
exit /b 1
