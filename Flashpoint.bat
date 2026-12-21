@echo off
setlocal
title Flashpoint
if not exist "%~dp0Client\FastLoad.dll" (
  echo Run pwsh -File Build.ps1 before starting Flashpoint.
  pause
  exit /b 1
)
cd /d "%~dp0Client" || exit /b 1
set "DOTNET_ROLL_FORWARD=Disable"
"dotnet\dotnet.exe" tModLoader.dll -steam %*
if errorlevel 1 (
  echo Launch failed. See Client\tModLoader-Logs\client.log.
  pause
  exit /b 1
)
