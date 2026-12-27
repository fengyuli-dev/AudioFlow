# Installs or removes AudioFlow's elevated sign-in task.
# Run through the matching .cmd files; they request administrator approval.

param(
    [switch]$Install,
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
$TaskName = 'AudioFlow'
$Root = $PSScriptRoot
$Exe = Join-Path $Root 'AudioFlow.exe'

function Assert-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($id)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'This script must run elevated. Use the matching .cmd file.'
    }
}

function Remove-TaskIfPresent([string]$Name) {
    if (Get-ScheduledTask -TaskName $Name -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName $Name -Confirm:$false
    }
}

if ($Install) {
    Assert-Admin
    if (-not (Test-Path -LiteralPath $Exe)) { throw "AudioFlow.exe not found at $Exe" }

    $action = New-ScheduledTaskAction -Execute $Exe -Argument '/watch' -WorkingDirectory $Root
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
    $principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew

    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
        -Principal $principal -Settings $settings -Force | Out-Null

    # A Startup-folder copy would compete with the elevated task's single-instance lock.
    $startupDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Startup'
    Get-ChildItem -LiteralPath $startupDir -Filter '*.lnk' -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^AudioFlow' } |
        Remove-Item -Force

    Start-ScheduledTask -TaskName $TaskName
    Write-Host 'AudioFlow is running and will start automatically at sign-in (highest privileges).'
    exit 0
}

if ($Remove) {
    Assert-Admin
    Remove-TaskIfPresent $TaskName
    Write-Host 'AudioFlow automatic sign-in has been removed. The application and settings are unchanged.'
    exit 0
}

Write-Host 'Use -Install or -Remove.'
exit 2
