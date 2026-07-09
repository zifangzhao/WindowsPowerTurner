@echo off
setlocal

set "SCRIPT_DIR=%~dp0"
set "PROJECT_PATH=%SCRIPT_DIR%src\AutoResearch.PowerTuner\AutoResearch.PowerTuner.csproj"
set "PUBLISH_DIR=%SCRIPT_DIR%artifacts\powertuner-publish"
set "INSTALLER_SCRIPT=%SCRIPT_DIR%installer\AutoResearch.PowerTuner.nsi"
set "NSIS_EXE=C:\Program Files (x86)\NSIS\makensis.exe"

if not exist "%NSIS_EXE%" (
  echo NSIS was not found at "%NSIS_EXE%".
  exit /b 1
)

dotnet publish "%PROJECT_PATH%" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=false -o "%PUBLISH_DIR%"
if errorlevel 1 (
  exit /b 1
)

"%NSIS_EXE%" "%INSTALLER_SCRIPT%"
if errorlevel 1 (
  exit /b 1
)

echo Installer created at "%SCRIPT_DIR%artifacts\WindowsPowerTurner.Setup.exe"
