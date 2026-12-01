# Copies the published app to an admin-only folder and points the logon task there.
# The app runs elevated without a UAC prompt, so the exe must live where normal users cannot write
# (otherwise any user-level program could replace it and get admin rights).
# Run from an elevated PowerShell:  .\deploy.ps1   (after dotnet publish ... -o publish)
param([string]$Source = (Join-Path $PSScriptRoot 'publish'))

$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script as administrator.' }
if (-not (Test-Path (Join-Path $Source 'CpuT.exe'))) { throw "CpuT.exe not found in $Source" }

$dest = Join-Path $env:ProgramFiles 'CpuT'
$exe = Join-Path $dest 'CpuT.exe'

# Stop the running app so its files can be replaced (it restores default power settings on normal exit;
# a forced stop leaves the last limit, which the app resets on its next start).
Get-Process CpuT -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

New-Item -ItemType Directory -Path $dest -Force | Out-Null
Copy-Item -Path (Join-Path $Source '*') -Destination $dest -Recurse -Force

$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory $dest
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$trigger.Delay = 'PT10S'
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName 'CpuT' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'CPU temperature overlay and thermal protection' -Force | Out-Null

Start-ScheduledTask -TaskName 'CpuT'
Start-Sleep -Seconds 3
$p = Get-Process CpuT -ErrorAction SilentlyContinue | Select-Object -First 1
"Deployed to $dest; task -> $((Get-ScheduledTask -TaskName 'CpuT').Actions[0].Execute); running: $([bool]$p)"
