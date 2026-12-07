@echo off
setlocal
if "%~1"=="" (
	call "%~f0" build
	exit /b
)
where py >nul 2>nul
if not errorlevel 1 (
	py -3 "%~dp0scripts\release.py" %*
) else (
	python "%~dp0scripts\release.py" %*
)
exit /b %errorlevel%
