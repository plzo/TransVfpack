@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoLogo -NoProfile -File "%~dp0scripts\Build-Portable.ps1"
set "BUILD_RESULT=%ERRORLEVEL%"
if not "%BUILD_RESULT%"=="0" echo Build failed. Review the error above.
if "%BUILD_RESULT%"=="0" echo Portable build completed. See local-only\release.
pause
exit /b %BUILD_RESULT%
