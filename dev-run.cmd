@echo off
rem Builds and starts Clipt.Recorder (dev build) in the background. Tray icon = red dot; Alt+Z saves a clip.
rem Settings: %APPDATA%\Clipt\settings.json   Log: %APPDATA%\Clipt\recorder.log   Clips: C:\Clipt\clips
set DOTNET_CLI_HOME=D:\dotnet\home
set NUGET_PACKAGES=D:\dotnet\nuget-packages
set TEMP=D:\dotnet\_tmp
set TMP=D:\dotnet\_tmp
set DOTNET_CLI_TELEMETRY_OPTOUT=1
cd /d "%~dp0src"
D:\dotnet\dotnet.exe build Clipt.Recorder -c Release -v q -nologo || (pause & exit /b 1)
powershell -NoProfile -Command "Start-Process -WindowStyle Hidden -FilePath 'D:\dotnet\dotnet.exe' -ArgumentList 'exec','\"%~dp0src\Clipt.Recorder\bin\Release\net11.0-windows\Clipt.Recorder.dll\"'"
echo Clipt draait (rode stip in het systeemvak). Afsluiten via rechtsklik op het icoon.
timeout /t 3 >nul
