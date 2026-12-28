@echo off
setlocal
cd /d "%~dp0"
set "DOTNET10=%LOCALAPPDATA%\Microsoft\dotnet-sdk10\dotnet.exe"
if not exist "%DOTNET10%" set "DOTNET10=dotnet"
"%DOTNET10%" publish OhiBoard.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o dist-net10-win-x64
endlocal
