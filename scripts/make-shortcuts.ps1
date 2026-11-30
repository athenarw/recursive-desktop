<#
.SYNOPSIS
    Adds Start menu shortcuts (with hotkeys) for the editor, Apply and Run.

.DESCRIPTION
    Start menu > Recursive Desktop:
      Recursive Desktop        opens the editor
      Recursive Desktop - Apply       puts open windows back in place     Ctrl+Alt+L
      Recursive Desktop - Run all       full staged startup                 Ctrl+Alt+Shift+L

    Windows only honours shortcut hotkeys for shortcuts in the Start menu or on the desktop.

.EXAMPLE
    .\scripts\make-shortcuts.ps1
.EXAMPLE
    .\scripts\make-shortcuts.ps1 -NoHotkeys
#>
[CmdletBinding()]
param(
    [switch]$NoHotkeys,
    # The layout the Apply/Run shortcuts use. Default: layouts-private\default.json
    [string]$Config
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
if (-not (Test-Path (Join-Path $dist 'recdeskw.exe'))) { throw "Build first:  .\scripts\build.ps1" }
$config = if ($Config) { (Resolve-Path $Config).Path } else { Join-Path $root 'layouts-private\default.json' }

$folder = Join-Path ([Environment]::GetFolderPath('Programs')) 'RecursiveDesktop'
New-Item -ItemType Directory -Force -Path $folder | Out-Null
$shell = New-Object -ComObject WScript.Shell

function New-Shortcut($name, $target, $arguments, $hotkey, $description) {
    $lnk = $shell.CreateShortcut((Join-Path $folder "$name.lnk"))
    $lnk.TargetPath = $target
    $lnk.Arguments = $arguments
    $lnk.WorkingDirectory = $dist
    $lnk.Description = $description
    if ($hotkey -and -not $NoHotkeys) { $lnk.Hotkey = $hotkey }
    $lnk.Save()
    Write-Host "  $name$(if ($hotkey -and -not $NoHotkeys) { "  ($hotkey)" })"
}

Write-Host "Shortcuts in $folder"
# The editor reopens whichever layout you had open last, so it gets no --config.
New-Shortcut 'Recursive Desktop' (Join-Path $dist 'RecursiveDesktop.exe') "" $null 'Edit the startup layout'
New-Shortcut 'Recursive Desktop - Apply' (Join-Path $dist 'recdeskw.exe') "apply --config `"$config`"" 'CTRL+ALT+L' 'Put open windows back in place'
New-Shortcut 'Recursive Desktop - Run all' (Join-Path $dist 'recdeskw.exe') "run --config `"$config`"" 'CTRL+ALT+SHIFT+L' 'Run the full staged startup'
