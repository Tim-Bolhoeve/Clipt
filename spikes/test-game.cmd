@echo off
rem Test 1: opname tijdens een game. Start dit, ga binnen 10 s naar je game en speel 30 s.
rem Daarna staat de clip in spikes\out\game\clip.mp4 en de cijfers in spikes\out\game\result.txt
cd /d "%~dp0"
D:\dotnet\dotnet.exe exec CaptureEncode\bin\Release\net11.0-windows\CaptureEncode.dll --delay 10 --seconds 30 --back 20 --out "%~dp0out\game" > "%~dp0out\game-result.txt" 2>&1
powershell -NoProfile -Command "[console]::beep(660,150); [console]::beep(880,250)"
type "%~dp0out\game-result.txt"
pause
