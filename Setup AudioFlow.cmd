@echo off
rem First-time setup: choose the headset, fallback output, and microphones.
"%~dp0AudioFlow.CommandLine.exe" /setup
echo.
pause
