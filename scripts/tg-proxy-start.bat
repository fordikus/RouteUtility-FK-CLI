@echo off
setlocal EnableExtensions
chcp 65001 >nul
title Zapret FK :: Запуск Telegram Прокси

:: Устанавливает и запускает фоновую службу Telegram MTProto WS Прокси (127.0.0.1:1443)

set "ROOT=%~dp0.."
set "EXE=%ROOT%\app\ZapretFK.Cli.exe"

net session >nul 2>&1
if %errorlevel% neq 0 (
    set "ELEVATE_TARGET=%~f0"
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath $env:ELEVATE_TARGET -Verb RunAs"
    exit /b 0
)

"%EXE%" --tg-start
if /i not "%~1"=="--no-pause" (
    echo.
    pause
)
exit /b %errorlevel%
