@echo off
setlocal
echo Removing the installed app (user data is kept) ...
taskkill /IM SillyTavern.exe /T /F >nul 2>&1
timeout /t 2 /nobreak >nul
rd /s /q "%LOCALAPPDATA%\Programs\SillyTavern" 2>nul
del /f /q "%USERPROFILE%\Desktop\SillyTavern.lnk" 2>nul
rd /s /q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\SillyTavern" 2>nul
echo Done. User data: %LOCALAPPDATA%\SillyTavern
pause
