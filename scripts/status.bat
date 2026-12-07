@echo off
setlocal EnableExtensions
chcp 65001 >nul
title Zapret FK :: Статус служб

:: Показывает состояние Zapret, драйвера WinDivert и фонового Telegram Прокси

set "ROOT=%~dp0.."
set "EXE=%ROOT%\app\ZapretFK.Cli.exe"

"%EXE%" --status
if /i not "%~1"=="--no-pause" (
    echo.
    pause
)
exit /b %errorlevel%
