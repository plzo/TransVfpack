@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoLogo -NoProfile -File "%~dp0scripts\Build-Installer.ps1"
set "BUILD_RESULT=%ERRORLEVEL%"
if not "%BUILD_RESULT%"=="0" echo Build failed. Review the error above.
if "%BUILD_RESULT%"=="0" echo Installer build completed. See local-only\release.
pause
exit /b %BUILD_RESULT%
