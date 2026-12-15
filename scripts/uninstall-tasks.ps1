<#
.SYNOPSIS
    Removes the Recursive Desktop scheduled tasks and the admin helper's copy in Program Files.
    Your layouts and the built exes in dist\ are left alone.
#>
#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$taskPath = '\RecursiveDesktop\'

foreach ($name in 'Logon', 'ElevatedApply', 'Scheduled') {
    if (Get-ScheduledTask -TaskPath $taskPath -TaskName $name -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskPath $taskPath -TaskName $name -Confirm:$false
        Write-Host "Removed $taskPath$name"
    }
}
# The scheduled start (Schedule menu) may live in the root folder instead.
if (Get-ScheduledTask -TaskPath '\' -TaskName 'RecursiveDesktop Scheduled' -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskPath '\' -TaskName 'RecursiveDesktop Scheduled' -Confirm:$false
    Write-Host "Removed \RecursiveDesktop Scheduled"
}

$secureDir = Join-Path $env:ProgramFiles 'RecursiveDesktop'
if (Test-Path $secureDir) { Remove-Item $secureDir -Recurse -Force; Write-Host "Removed $secureDir" }

# Remove the empty task folder too.
try {
    $svc = New-Object -ComObject Schedule.Service
    $svc.Connect()
    $folder = $svc.GetFolder('\RecursiveDesktop')
    if ($folder.GetTasks(1).Count -eq 0) { $svc.GetFolder('\').DeleteFolder('RecursiveDesktop', 0); Write-Host "Removed folder \RecursiveDesktop" }
} catch { }
