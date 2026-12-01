@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install-user-release.ps1"
if errorlevel 1 (
  echo.
  echo FFXI Texture Foundry setup did not finish. Review the error above.
  pause
  exit /b 1
)
endlocal
