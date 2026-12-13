@echo off
setlocal
set "servoBuild=%TEMP%\DrawingRobotCalibration"
set "servoMode="
if "%~1"=="--cameras" (
    set "servoBuild=%TEMP%\DrawingRobotCameras"
    set "servoMode=--cameras"
)
dotnet build "%~dp0ServoCalibration.csproj" --artifacts-path "%servoBuild%" --nologo
if errorlevel 1 (
    pause
    exit /b 1
)
start "" "%servoBuild%\bin\ServoCalibration\debug\ServoCalibration.exe" %servoMode%
