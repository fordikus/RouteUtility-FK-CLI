@echo off
setlocal EnableExtensions
chcp 65001 >nul
title Zapret FK CLI

:: Главная точка входа Zapret FK CLI (интерактивное меню)
:: Поддерживаемые аргументы: --no-splash, --status, --start, --stop, --tg-start, --tg-stop, --tg-status

set "ROOT=%~dp0"
set "EXE=%ROOT%app\ZapretFK.Cli.exe"

if /i "%~1"=="--help" goto :run_direct
if /i "%~1"=="-h" goto :run_direct
if /i "%~1"=="--status" goto :run_direct
if /i "%~1"=="--tg-status" goto :run_direct

net session >nul 2>&1
if %errorlevel% neq 0 (
    set "ELEVATE_TARGET=%~f0"
    set "ELEVATE_ARGS=%*"
    powershell -NoProfile -ExecutionPolicy Bypass -Command "if ($env:ELEVATE_ARGS) { Start-Process -FilePath $env:ELEVATE_TARGET -ArgumentList $env:ELEVATE_ARGS -Verb RunAs } else { Start-Process -FilePath $env:ELEVATE_TARGET -Verb RunAs }"
    exit /b 0
)

:run_direct
if not exist "%EXE%" (
    if exist "%ROOT%src\build.bat" (
        echo [Zapret FK CLI] Сборка исполняемого файла...
        call "%ROOT%src\build.bat" --no-pause
    )
)

if not exist "%EXE%" (
    echo [ОШИБКА] Не найден "%EXE%". Переустановите релиз или запустите src\build.bat.
    pause
    exit /b 1
)

if "%~1"=="" if not defined WT_SESSION (
    if exist "%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe" (
        start "" "%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe" -w new --title "Zapret FK CLI" "%EXE%" --wt-launched
        exit /b 0
    )
)

"%EXE%" %*
exit /b %errorlevel%
