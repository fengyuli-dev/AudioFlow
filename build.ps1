# AudioFlow build script (Windows PowerShell 5.1+, .NET Framework 4.x).
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1
# Produces AudioFlow.exe and AudioFlow.CommandLine.exe in the project root.

$ErrorActionPreference = 'Stop'

$Csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$Root = $PSScriptRoot
$Source = Join-Path $Root 'src'
$Refs = @(
    '/r:System.Web.Extensions.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.Drawing.dll'
)
$Sources = @('AudioFlow.cs', 'AudioOutput.cs', 'InzoneHid.cs')

function Fail([string]$Message) {
    Write-Host "BUILD FAILED: $Message" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path -LiteralPath $Csc)) { Fail "csc.exe not found at $Csc" }
foreach ($file in $Sources) {
    $path = Join-Path $Source $file
    if (-not (Test-Path -LiteralPath $path)) { Fail "missing source file: $path" }
}

function Invoke-Csc([string[]]$Arguments) {
    Write-Host ''
    Write-Host ('csc ' + ($Arguments -join ' ')) -ForegroundColor Cyan
    $output = & $Csc @Arguments 2>&1
    $code = $LASTEXITCODE
    if ($output) { $output | ForEach-Object { Write-Host $_ } }
    if ($code -ne 0) { Fail "csc exited with code $code" }
    $text = ($output | Out-String)
    if ($text -match '(?im)^\s*.*\b(error|warning)\s+(CS|BC)\d+') {
        Fail 'csc reported errors or warnings (see above)'
    }
    if ($text.Trim().Length -ne 0) {
        Fail 'csc produced unexpected output (expected a silent, warning-free build)'
    }
    Write-Host 'OK: zero errors, zero warnings.' -ForegroundColor Green
}

Push-Location $Root
try {
    $inputs = @($Sources | ForEach-Object { Join-Path 'src' $_ })
    Invoke-Csc (@('/nologo', '/warn:4', '/warnaserror+', '/target:winexe', '/optimize+', '/out:AudioFlow.exe') + $inputs + $Refs)
    Invoke-Csc (@('/nologo', '/warn:4', '/warnaserror+', '/target:exe', '/optimize+', '/out:AudioFlow.CommandLine.exe') + $inputs + $Refs)
}
finally {
    Pop-Location
}

foreach ($exe in @('AudioFlow.exe', 'AudioFlow.CommandLine.exe')) {
    $path = Join-Path $Root $exe
    if (-not (Test-Path -LiteralPath $path)) { Fail "missing output: $exe" }
}

Write-Host ''
Get-ChildItem -LiteralPath $Root -Filter 'AudioFlow*.exe' |
    Select-Object Name, Length, LastWriteTime |
    Format-Table -AutoSize |
    Out-String |
    Write-Host
Write-Host 'BUILD OK' -ForegroundColor Green
exit 0
