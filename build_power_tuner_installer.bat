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

set "APP_VERSION="
set "APP_FILE_VERSION="
for /f "tokens=1,2 delims=;" %%A in ('powershell.exe -NoProfile -NonInteractive -Command "$v = (Get-Item -LiteralPath (Join-Path $env:PUBLISH_DIR 'WindowsPowerTurner.dll') -ErrorAction Stop).VersionInfo; '{0};{1}.{2}.{3}.{4}' -f ($v.ProductVersion.Split('+')[0]), $v.FileMajorPart, $v.FileMinorPart, $v.FileBuildPart, $v.FilePrivatePart"') do (
  set "APP_VERSION=%%A"
  set "APP_FILE_VERSION=%%B"
)
if not defined APP_VERSION goto version_error
if not defined APP_FILE_VERSION goto version_error

"%NSIS_EXE%" "/DAPP_VERSION=%APP_VERSION%" "/DAPP_FILE_VERSION=%APP_FILE_VERSION%" "%INSTALLER_SCRIPT%"
if errorlevel 1 (
  exit /b 1
)

echo Installer %APP_VERSION% created at "%SCRIPT_DIR%artifacts\WindowsPowerTurner.Setup.exe"
exit /b 0

:version_error
echo Could not read the version from the published WindowsPowerTurner.dll.
exit /b 1
