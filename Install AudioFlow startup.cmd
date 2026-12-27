@echo off
rem Registers an elevated sign-in task for AudioFlow and starts it now.
rem Asks for administrator approval once. The script path is Base64 encoded
rem so spaces and special characters in the folder name are handled safely.
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s = '%~dp0startup.ps1'; $q = [char]39; $c = '& ' + $q + $s + $q + ' -Install'; $b = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($c)); Start-Process -FilePath powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-EncodedCommand',$b"
echo.
echo If you approved the UAC prompt, AudioFlow is running and will start automatically at sign-in.
timeout /t 4 >nul
