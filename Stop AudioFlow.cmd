@echo off
rem Stops the AudioFlow background helper. Your keys go back to normal immediately.
"%~dp0AudioFlow.CommandLine.exe" /stop
echo.
echo AudioFlow stopped. Page Up/Page Down are back to normal and automatic audio routing is off.
timeout /t 3 >nul
