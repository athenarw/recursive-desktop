<#
.SYNOPSIS
    Registers the two scheduled tasks that run your layout at logon.

.DESCRIPTION
    \RecursiveDesktop\Logon
        Runs "recdeskw.exe run" with normal rights when you log on, after a delay
        so Windows can finish its own startup first.

    \RecursiveDesktop\ElevatedApply
        Has no trigger. recdesk.exe starts it on demand (no UAC prompt) to place windows that
        run as admin, such as Task Manager, which a normal process isn't allowed to move.
        It only runs "apply --elevated-only": it never launches programs, never writes files,
        and never runs the external virtual-desktop tool.

        Your normal account is given read + run permission on this task (not write), because a task created
        from an admin window can otherwise be invisible to recdesk.exe, which runs with normal rights.

        Because it runs with admin rights, it runs a copy of recdeskw.exe in
        C:\Program Files\RecursiveDesktop, which only admins can change. (Running the copy in dist\,
        which any program you run can overwrite, would let malware get admin rights silently.)
        Re-run this script after rebuilding to update that copy.

    Run this from an elevated PowerShell, because creating a "highest privileges" task and
    writing to Program Files need admin.

.EXAMPLE
    .\scripts\install-tasks.ps1
.EXAMPLE
    .\scripts\install-tasks.ps1 -Config .\layouts-private\work.json -DelaySeconds 90 -LayoutProfile light
.EXAMPLE
    .\scripts\install-tasks.ps1 -NoElevatedHelper     # skip the admin helper; Task Manager keeps its own position
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [int]$DelaySeconds = 45,
    # The layout file to run at logon. Default: layouts-private\default.json
    [string]$Config,
    # A subset name from the layout's "profiles"; blank = every ticked program.
    [string]$LayoutProfile,
    [switch]$NoElevatedHelper
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'dist\recdeskw.exe'
if (-not (Test-Path $exe)) { throw "Build first:  .\scripts\build.ps1" }
if (-not $Config) { $Config = Join-Path $root 'layouts-private\default.json' }
if (-not (Test-Path $Config)) { throw "Layout not found: $Config  (open the editor and save one, or pass -Config)" }
$Config = (Resolve-Path $Config).Path

$user = "$env:USERDOMAIN\$env:USERNAME"
$taskPath = '\RecursiveDesktop\'
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -MultipleInstances IgnoreNew -StartWhenAvailable

# 1. At logon, normal rights.
$runArgs = "run --config `"$Config`""
if ($LayoutProfile) { $runArgs += " --profile `"$LayoutProfile`"" }
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$trigger.Delay = "PT$($DelaySeconds)S"
$action = New-ScheduledTaskAction -Execute $exe -Argument $runArgs -WorkingDirectory (Split-Path $exe)
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskPath $taskPath -TaskName 'Logon' -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Force `
    -Description 'Opens your programs in stages and places their windows (Recursive Desktop).' | Out-Null
Write-Host "Registered ${taskPath}Logon  (runs $DelaySeconds s after logon, layout: $Config)" -ForegroundColor Green

if ($NoElevatedHelper) {
    if (Get-ScheduledTask -TaskPath $taskPath -TaskName 'ElevatedApply' -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskPath $taskPath -TaskName 'ElevatedApply' -Confirm:$false
        Write-Host "Removed ${taskPath}ElevatedApply"
    }
} else {
    # 2. On demand, admin rights, only places windows. Runs a copy only admins can modify.
    $secureDir = Join-Path $env:ProgramFiles 'RecursiveDesktop'
    New-Item -ItemType Directory -Force -Path $secureDir | Out-Null
    $secureExe = Join-Path $secureDir 'recdeskw.exe'
    Copy-Item $exe $secureExe -Force
    $action2 = New-ScheduledTaskAction -Execute $secureExe -Argument "apply --elevated-only --wait 60 --config `"$Config`"" `
        -WorkingDirectory $secureDir
    $principal2 = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
    Register-ScheduledTask -TaskPath $taskPath -TaskName 'ElevatedApply' -Action $action2 `
        -Principal $principal2 -Settings $settings -Force `
        -Description 'Places windows that run as admin, e.g. Task Manager (Recursive Desktop). Started by recdesk.exe; never launches programs.' | Out-Null
    Write-Host "Registered ${taskPath}ElevatedApply  (runs $secureExe)" -ForegroundColor Green

    # A task registered from an admin window can be invisible to your normal (non-admin) account, so recdesk.exe,
    # which runs with normal rights, can't find or start it. Give your account read + run on this one task.
    # Not write: changing the task would mean choosing what runs with admin rights.
    try {
        $sid = ([Security.Principal.NTAccount]$user).Translate([Security.Principal.SecurityIdentifier]).Value
        $svc = New-Object -ComObject Schedule.Service
        $svc.Connect()
        $folder = $svc.GetFolder($taskPath.TrimEnd('\'))
        $task = $folder.GetTask('ElevatedApply')
        $sddl = $task.GetSecurityDescriptor(4)          # 4 = the DACL (who may do what)
        $ace = "(A;;GRGX;;;$sid)"                       # allow: generic read + generic execute
        if ($sddl -notlike "*$ace*") { $task.SetSecurityDescriptor($sddl + $ace, 0) }
        # the folder too, read only, in case Windows checks it before the task (read doesn't allow adding tasks)
        $fsddl = $folder.GetSecurityDescriptor(4)
        $face = "(A;;GR;;;$sid)"
        if ($fsddl -notlike "*$face*") { $folder.SetSecurityDescriptor($fsddl + $face, 0) }
        Write-Host "Allowed $user to see and start ${taskPath}ElevatedApply (not change it)" -ForegroundColor Green
    } catch {
        Write-Warning ("Couldn't give $user permission to start ${taskPath}ElevatedApply: $($_.Exception.Message). " +
            "Recursive Desktop will keep warning that Task Manager can't be moved. Re-run this script from an admin PowerShell.")
    }
}

Write-Host ""
Write-Host "Test it now without logging off:  Start-ScheduledTask -TaskPath '$taskPath' -TaskName 'Logon'"
Write-Host "Remember to turn off the programs' own 'launch at login' (Settings > Apps > Startup)."
