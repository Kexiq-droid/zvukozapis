@echo off
setlocal
pushd "%~dp0" || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0SetupASR.ps1"
set "result=%ERRORLEVEL%"
popd
if not "%result%"=="0" echo Setup failed. Check Python 3.11 x64 and the messages above.
if "%result%"=="0" echo Setup complete. Restart the application.
pause
exit /b %result%
