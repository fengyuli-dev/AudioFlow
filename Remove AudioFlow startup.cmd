@echo off
rem Removes AudioFlow's elevated automatic sign-in task. The app and settings stay installed.
rem See "Install AudioFlow startup.cmd" for why the command is Base64 encoded.
powershell -NoProfile -ExecutionPolicy Bypass -Command "$s = '%~dp0startup.ps1'; $q = [char]39; $c = '& ' + $q + $s + $q + ' -Remove'; $b = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($c)); Start-Process -FilePath powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-EncodedCommand',$b"
echo.
echo If you approved the UAC prompt, AudioFlow automatic sign-in has been removed.
timeout /t 4 >nul
