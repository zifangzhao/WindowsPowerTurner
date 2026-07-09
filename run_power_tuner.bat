@echo off
setlocal

set "SCRIPT_DIR=%~dp0"
set "PROJECT_PATH=%SCRIPT_DIR%src\AutoResearch.PowerTuner\AutoResearch.PowerTuner.csproj"
set "OUTPUT_DIR=%SCRIPT_DIR%src\AutoResearch.PowerTuner\bin\Debug\net8.0-windows"
set "APP_EXE=%OUTPUT_DIR%\WindowsPowerTurner.exe"

net session >nul 2>&1
if not "%errorlevel%"=="0" (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)

dotnet build "%PROJECT_PATH%" -c Debug
if errorlevel 1 (
  pause
  exit /b 1
)

start "" "%APP_EXE%"
