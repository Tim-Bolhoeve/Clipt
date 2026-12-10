@echo off
rem Builds Clipt (recorder + window), copies both into .\run and starts the recorder in the background.
rem Close a running Clipt first (tray icon > Afsluiten), otherwise the copy fails / the new one won't start.
rem Tray icon = red dot; Alt+Z saves a clip; double-click the icon opens the Clipt window.
rem Settings: %APPDATA%\Clipt\settings.json   Logs: %APPDATA%\Clipt\*.log   Clips: C:\Clipt\clips
set DOTNET_CLI_HOME=D:\dotnet\home
set NUGET_PACKAGES=D:\dotnet\nuget-packages
set TEMP=D:\dotnet\_tmp
set TMP=D:\dotnet\_tmp
set DOTNET_CLI_TELEMETRY_OPTOUT=1
cd /d "%~dp0src"
D:\dotnet\dotnet.exe build Clipt.Recorder -c Release -v q -nologo || (pause & exit /b 1)
D:\dotnet\dotnet.exe build Clipt -c Release -v q -nologo || (pause & exit /b 1)
robocopy "%~dp0build\Release\Clipt.Recorder" "%~dp0run" /E /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 (echo Kopieren mislukt - draait Clipt nog? & pause & exit /b 1)
robocopy "%~dp0build\Release\Clipt" "%~dp0run" /E /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 (echo Kopieren mislukt - is het Clipt-venster nog open? & pause & exit /b 1)
powershell -NoProfile -Command "Start-Process -WindowStyle Hidden -FilePath 'D:\dotnet\dotnet.exe' -ArgumentList 'exec','\"%~dp0run\Clipt.Recorder.dll\"'"
echo Clipt draait (rode stip in het systeemvak). Dubbelklik op het icoon voor het venster.
timeout /t 3 >nul
