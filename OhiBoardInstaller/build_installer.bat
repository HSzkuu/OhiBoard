@echo off
setlocal
cd /d "%~dp0"

set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [ERROR] csc.exe not found.
    exit /b 1
)

if not exist "..\OhiBoard\dist-net10-win-x64\OhiBoard.exe" (
    echo [ERROR] Please publish OhiBoard first.
    exit /b 1
)

echo [1/3] Compiling root launcher OhiBoardLauncher.exe...
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /utf8output /win32icon:"..\OhiBoard\Assets\OhiBoard.ico" /out:"OhiBoardLauncher.exe" /reference:System.dll /reference:System.Windows.Forms.dll LauncherProgram.cs
if errorlevel 1 (
    echo [ERROR] Launcher build failed!
    exit /b 1
)

echo [2/3] Packaging payload.zip...
powershell -NoProfile -ExecutionPolicy Bypass -File "pack_payload.ps1"
if errorlevel 1 (
    echo [ERROR] Failed to create payload.zip
    exit /b 1
)

set "VER=%~1"
if "%VER%"=="" for /f "usebackq delims=" %%i in (`powershell -NoProfile -Command '(Select-Xml -Path "..\OhiBoard\OhiBoard.csproj" -XPath "//Version").Node.InnerText'`) do set "VER=%%i"
if "%VER%"=="" set "VER=0.0.0"
for /f "usebackq delims=" %%i in (`git rev-parse --short=7 HEAD 2^>nul`) do set "GITHASH=%%i"
if "%GITHASH%"=="" set "GITHASH=local"
if "%VER%"=="%VER:-=%" set "VER=%VER%-%GITHASH%"
echo [3/3] Compiling OhiBoard-Setup-%VER%.exe...
if not exist "output" mkdir "output"
> "BuildVersion.g.cs" echo namespace OhiBoardInstaller { internal static partial class Program { public const string AppVersion = "%VER%"; } }

"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /utf8output /win32icon:"..\OhiBoard\Assets\OhiBoard.ico" /win32manifest:"app.manifest" /resource:"payload.zip",payload.zip /resource:"..\OhiBoard\Assets\OhiBoard.ico",OhiBoard.ico /resource:"..\OhiBoard\Assets\OhiBoard_256.png",OhiBoard_256.png /resource:"..\OhiBoard\Assets\Fonts\megamaru.ttf",megamaru.ttf /out:"output\OhiBoard-Setup-%VER%.exe" /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll InstallerProgram.cs BuildVersion.g.cs

if errorlevel 1 (
    echo [ERROR] Installer build failed!
    del /q BuildVersion.g.cs >nul 2>&1
    exit /b 1
)

del /q payload.zip >nul 2>&1
del /q OhiBoardLauncher.exe >nul 2>&1
del /q BuildVersion.g.cs >nul 2>&1
echo [OK] Built output\OhiBoard-Setup-%VER%.exe
endlocal
