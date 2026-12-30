@echo off
setlocal
cd /d "%~dp0"

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [ERROR] csc.exe not found.
    exit /b 1
)

if not exist "..\dist" mkdir "..\dist"

"%CSC%" /nologo /target:exe /optimize+ /platform:anycpu /utf8output /out:"..\dist\CustomOneKeyStart.exe" /reference:System.dll /reference:System.ServiceProcess.dll src\Config.cs src\Logger.cs src\UvcXuDetector.cs src\SerialTrigger.cs src\ProcessLauncher.cs src\CustomOneKeyStartService.cs src\Program.cs

if errorlevel 1 (
    echo [ERROR] Build failed!
    exit /b 1
)

copy /y config.ini ..\dist\ >nul 2>&1
copy /y probe_camera.bat ..\dist\ >nul 2>&1
echo [OK] Built ..\dist\CustomOneKeyStart.exe
endlocal
