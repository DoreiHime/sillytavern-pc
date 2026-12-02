@echo off
chcp 65001 >nul
echo Installing SillyTavern for the current user ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
echo.
pause
