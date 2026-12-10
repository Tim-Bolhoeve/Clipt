@echo off
rem Test 2: zit in een Discord-call waarin iemand praat (of speel een Discord-geluid af), start dit en laat 15 s lopen.
rem WAV-bestanden per spoor staan daarna in spikes\out\discord\
cd /d "%~dp0"
D:\dotnet\dotnet.exe exec AudioLoopback\bin\Release\net11.0-windows\AudioLoopback.dll --seconds 15 --out "%~dp0out\discord"
pause
