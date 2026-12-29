<#
.SYNOPSIS
    Registers a Windows Scheduled Task so EmberHUD starts automatically at login without a UAC prompt.
.PARAMETER ExePath
    Optional full path to EmberHUD.exe. Defaults to looking next to this script or in bin\Release\net10.0-windows.
#>
param(
    [string]$ExePath
)

$ErrorActionPreference = 'Stop'

# Self-elevate if not running as Administrator
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($ExePath) { $argsList += @('-ExePath', "`"$ExePath`"") }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argsList -Wait
    exit
}

if (-not $ExePath) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $candidates = @(
        (Join-Path $PSScriptRoot 'EmberHUD.exe'),
        (Join-Path $repoRoot 'EmberHUD.exe'),
        (Join-Path $repoRoot 'bin\Release\net10.0-windows\EmberHUD.exe')
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { $ExePath = (Resolve-Path $c).Path; break }
    }
}

if (-not $ExePath -or -not (Test-Path $ExePath)) {
    throw "EmberHUD.exe not found. Pass -ExePath 'C:\Path\To\EmberHUD.exe' or build the project first."
}

$workDir = Split-Path -Parent $ExePath
$userId = "$env:USERDOMAIN\$env:USERNAME"
$taskName = 'EmberHUD_AutoStart'

$action = New-ScheduledTaskAction -Execute $ExePath -WorkingDirectory $workDir
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $userId
$trigger.Delay = 'PT2S'
$principal = New-ScheduledTaskPrincipal -UserId $userId -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -MultipleInstances IgnoreNew `
    -Priority 6

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'Starts EmberHUD automatically at login with ETW FPS privileges (no UAC prompt).' -Force | Out-Null

Write-Host "Registered '$taskName' -> $ExePath" -ForegroundColor Green
Write-Host "EmberHUD will now launch automatically at Windows login without a UAC prompt." -ForegroundColor Cyan
