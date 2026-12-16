@echo off
setlocal
if not exist "%~dp0scripts\install-user-release.ps1" (
  echo Extract the whole zip first, then run this file from the extracted folder.
  pause
  exit /b 1
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install-user-release.ps1" %*
if errorlevel 1 (
  echo.
  echo FFXI Texture Foundry setup did not finish. Review the error above.
  pause
  exit /b 1
)
endlocal
