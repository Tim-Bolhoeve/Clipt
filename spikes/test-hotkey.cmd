@echo off
rem Test 3: start dit, ga naar je game en druk een paar keer Alt+Z binnen 30 s. Kijk daarna hoeveel keer hij het zag.
cd /d "%~dp0"
D:\dotnet\dotnet.exe exec HotkeyCheck\bin\Release\net11.0-windows\HotkeyCheck.dll --wait 30
pause
