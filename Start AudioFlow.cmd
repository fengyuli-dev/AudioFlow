@echo off
rem Starts AudioFlow for the current user. Run "Start AudioFlow (as admin).cmd"
rem if you need the hotkeys inside elevated applications.
if not exist "%~dp0settings.json" (
    echo No settings.json found. Running first-time setup...
    "%~dp0AudioFlow.CommandLine.exe" /setup
    if errorlevel 1 (
        pause
        exit /b 1
    )
)
start "" "%~dp0AudioFlow.exe" /watch
