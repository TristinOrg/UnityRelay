@echo off
if "%~1"=="" (
    "%~dp0UnityRelay.exe" --help
    exit /b 0
)
"%~dp0UnityRelay.exe" %*
exit /b %errorlevel%
