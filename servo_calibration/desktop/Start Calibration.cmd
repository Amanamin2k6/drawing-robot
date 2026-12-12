@echo off
setlocal
set "servoBuild=%TEMP%\DrawingRobotCalibration"
dotnet build "%~dp0ServoCalibration.csproj" --artifacts-path "%servoBuild%" --nologo
if errorlevel 1 (
    pause
    exit /b 1
)
start "" "%servoBuild%\bin\ServoCalibration\debug\ServoCalibration.exe"
