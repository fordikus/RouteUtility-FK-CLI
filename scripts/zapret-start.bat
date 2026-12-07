@echo off
setlocal EnableExtensions
chcp 65001 >nul
title Zapret FK :: Быстрый запуск

:: Запускает выбранную в конфигурации стратегию Zapret в фоне (без открытия меню)

set "ROOT=%~dp0.."
set "EXE=%ROOT%\app\ZapretFK.Cli.exe"

net session >nul 2>&1
if %errorlevel% neq 0 (
    set "ELEVATE_TARGET=%~f0"
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath $env:ELEVATE_TARGET -Verb RunAs"
    exit /b 0
)

"%EXE%" --start
if /i not "%~1"=="--no-pause" (
    echo.
    pause
)
exit /b %errorlevel%
