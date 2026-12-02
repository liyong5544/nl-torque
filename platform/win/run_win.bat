@echo off
setlocal
cd /d "%~dp0"
echo Building Windows x64 application and desktop shortcut...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\package.ps1" -CreateDesktopShortcut
if errorlevel 1 (
  echo.
  echo Build failed. See the error above and README.md.
  pause
  exit /b 1
)
echo.
echo Done. Open NL Torque V4 on your desktop.
pause
