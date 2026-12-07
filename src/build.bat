@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"

echo Building Zapret FK CLI (Release, self-contained)...
if exist "%~dp0..\app" rmdir /s /q "%~dp0..\app"
dotnet publish ZapretFK.Cli.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "%~dp0..\app"
if errorlevel 1 (
    echo [ERROR] Build failed!
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

echo Build succeeded: %~dp0..\app\ZapretFK.Cli.exe
if /i not "%~1"=="--no-pause" pause
exit /b 0
