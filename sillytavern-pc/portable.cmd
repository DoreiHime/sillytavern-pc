@echo off
rem Portable mode: keep user data (config, characters, chats) next to the exe.
set "ST_DESKTOP_USER_DATA=%~dp0userdata"
start "" "%~dp0SillyTavern.exe"
