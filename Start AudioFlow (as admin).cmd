@echo off
rem Starts AudioFlow with administrator rights (Windows shows a UAC prompt).
rem Elevation lets the output hotkeys work in applications that run as administrator.
rem For automatic elevated startup without a prompt, run "Install AudioFlow startup.cmd" once.
if not exist "%~dp0settings.json" (
    echo No settings.json found. Running first-time setup...
    "%~dp0AudioFlow.CommandLine.exe" /setup
    if errorlevel 1 (
        pause
        exit /b 1
    )
)
powershell -NoProfile -Command "Start-Process -FilePath '%~dp0AudioFlow.exe' -ArgumentList '/watch' -Verb RunAs"
