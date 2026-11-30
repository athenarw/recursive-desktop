<#
.SYNOPSIS
    Builds recdesk.exe, recdeskw.exe and RecursiveDesktop.exe into .\dist.

.DESCRIPTION
    Needs the .NET 10 SDK (winget install Microsoft.DotNet.SDK.10).
    The exes are framework-dependent single files: small, fast to start, and they use the
    .NET 10 runtime that comes with the SDK.

.EXAMPLE
    .\scripts\build.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "The .NET SDK isn't installed. Install it with:  winget install Microsoft.DotNet.SDK.10"
}

# Don't overwrite exes that are running.
$running = Get-Process recdesk, recdeskw, RecursiveDesktop -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($dist, [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    throw "Close these first: $($running.ProcessName -join ', ')"
}

$projects = @(
    'src\RecursiveDesktop.Cli\RecursiveDesktop.Cli.csproj',
    'src\RecursiveDesktop.CliHidden\RecursiveDesktop.CliHidden.csproj',
    'src\RecursiveDesktop.Editor\RecursiveDesktop.Editor.csproj'
)

foreach ($p in $projects) {
    Write-Host "Building $p" -ForegroundColor Cyan
    dotnet publish (Join-Path $root $p) `
        -c $Configuration -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -p:DebugType=embedded `
        -o $dist --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $p" }
}

Write-Host ""
Write-Host "Built into $dist" -ForegroundColor Green
Get-ChildItem $dist -Filter *.exe | ForEach-Object { Write-Host "  $($_.Name)" }
Write-Host ""
Write-Host "Next: .\dist\RecursiveDesktop.exe to set up the layout, then .\scripts\install-tasks.ps1 (as admin)."
