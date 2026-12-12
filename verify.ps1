#requires -Version 5.1
<#
.SYNOPSIS
Builds the solution and runs the Chat.Verification suites.

.PARAMETER Interop
Also run verify_interop.py, which checks the Python CLI against the C# server
and the C# CLI against the Python server.

.PARAMETER Suite
Run a single suite instead of all of them: unit, module2, module3, cli, gui,
or robustness.
#>
[CmdletBinding()]
param(
    [switch]$Interop,
    [string]$Suite = 'all'
)

$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot

function Resolve-Dotnet {
    $local = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (Test-Path $local) {
        $env:DOTNET_ROOT = Split-Path -Parent $local
        return $local
    }
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }
    throw 'dotnet was not found. Install the .NET 8 SDK or add it to PATH.'
}

$dotnet = Resolve-Dotnet

Write-Host 'Building Chat.sln...'
& $dotnet build (Join-Path $repo 'Chat.sln') -v:minimal
if ($LASTEXITCODE -ne 0) {
    throw 'Build failed.'
}

Write-Host ''
Write-Host "Running verification suite: $Suite"
& $dotnet run --project (Join-Path $repo 'tests\Chat.Verification') --no-build -- $Suite
if ($LASTEXITCODE -ne 0) {
    throw "Verification suite '$Suite' failed."
}

if ($Interop) {
    $python = Get-Command python -ErrorAction SilentlyContinue
    if (-not $python) {
        Write-Warning 'Python was not found; skipping the cross-language interop check.'
        return
    }
    Write-Host ''
    Write-Host 'Running cross-language interop check...'
    & $python.Source (Join-Path $repo 'verify_interop.py')
    if ($LASTEXITCODE -ne 0) {
        throw 'Cross-language interop check failed.'
    }
}

Write-Host ''
Write-Host 'Verification complete.'
