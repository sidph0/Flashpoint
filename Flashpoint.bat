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
set "defaults="
if "%~1"=="" set "defaults=-profile Fargo -fixed"
"dotnet\dotnet.exe" exec --runtimeconfig tModLoader.runtimeconfig.json --depsfile tModLoader.deps.json --additionalprobingpath Libraries Forge.dll --ensure %defaults% %*
set "mode="
if not "%errorlevel%"=="0" (
  echo The fixed pack is not ready. Flashpoint starts in normal mode, which loads slower.
  set "mode=-nofixed"
)
"dotnet\dotnet.exe" tModLoader.dll -steam %defaults% %* %mode%
if errorlevel 1 (
  echo Launch failed. See Client\tModLoader-Logs\client.log.
  pause
  exit /b 1
)
