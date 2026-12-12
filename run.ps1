#requires -Version 5.1
<#
.SYNOPSIS
Builds the solution and launches a demo: server, terminal client, and GUI.

.DESCRIPTION
Starts each component in its own window with temporary-friendly defaults.
The server window must stay open for the clients to work; press Ctrl+C there
to stop the server. Close the client windows to leave the chat.

Run it from PowerShell as .\run.ps1, or double-click run.cmd if the PowerShell
execution policy blocks scripts on your machine.
#>
[CmdletBinding()]
param(
    [string]$ServerHost = '127.0.0.1',
    [int]$Port = 5000,
    [string]$SpoolDir = 'spool',
    [string]$DownloadDir = 'downloads',
    [string]$CliUser = 'alice',
    [string]$GuiUser = 'bob',
    [switch]$NoGui
)

$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot

function Resolve-Dotnet {
    $local = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (Test-Path $local) {
        # The apphost needs DOTNET_ROOT when .NET is not installed machine-wide.
        $env:DOTNET_ROOT = Split-Path -Parent $local
        return $local
    }
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }
    throw 'dotnet was not found. Install the .NET 8 SDK or add it to PATH.'
}

function Quote-Argument([string]$value) {
    if ($value -match '\s|"') {
        return '"' + $value.Replace('"', '\"') + '"'
    }
    return $value
}

$dotnet = Resolve-Dotnet
$guiExe = Join-Path $repo 'src\Chat.Gui\bin\Debug\net8.0-windows\Chat.Gui.exe'

Write-Host 'Building Chat.sln...'
& $dotnet build (Join-Path $repo 'Chat.sln') -v:minimal
if ($LASTEXITCODE -ne 0) {
    throw 'Build failed.'
}

$serverArguments = @(
    'run', '--project', 'src/Chat.Server', '--no-build', '--',
    '--host', $ServerHost,
    '--port', $Port,
    '--spool-dir', (Quote-Argument $SpoolDir)
) -join ' '

Write-Host "Starting server on ${ServerHost}:${Port}..."
$server = Start-Process -FilePath $dotnet -ArgumentList $serverArguments `
    -WorkingDirectory $repo -PassThru

$deadline = (Get-Date).AddSeconds(20)
$ready = $false
$canQueryTcp = $null -ne (Get-Command Get-NetTCPConnection -ErrorAction SilentlyContinue)
while ((Get-Date) -lt $deadline) {
    if ($server.HasExited) {
        throw 'The server exited during startup. Check its window for the error.'
    }
    if ($canQueryTcp) {
        $listeners = @(Get-NetTCPConnection -LocalPort $Port -State Listen `
                -ErrorAction SilentlyContinue)
        if ($listeners.Count -gt 0) {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    else {
        $client = New-Object System.Net.Sockets.TcpClient
        try {
            $client.Connect($ServerHost, $Port)
            $ready = $true
            break
        }
        catch {
            Start-Sleep -Milliseconds 250
        }
        finally {
            $client.Close()
        }
    }
}
if (-not $ready) {
    & taskkill /PID $server.Id /T /F | Out-Null
    throw "Timed out waiting for the server on ${ServerHost}:${Port}."
}

$cliArguments = @(
    'run', '--project', 'src/Chat.Cli', '--no-build', '--',
    '--host', $ServerHost,
    '--port', $Port,
    '--username', $CliUser,
    '--download-dir', (Quote-Argument $DownloadDir)
) -join ' '
Start-Process -FilePath $dotnet -ArgumentList $cliArguments `
    -WorkingDirectory $repo | Out-Null

if (-not $NoGui) {
    if (-not (Test-Path $guiExe)) {
        throw "GUI executable not found: $guiExe"
    }
    $guiArguments = @(
        '--host', $ServerHost,
        '--port', $Port,
        '--username', $GuiUser,
        '--download-dir', (Quote-Argument $DownloadDir)
    ) -join ' '
    $gui = Start-Process -FilePath $guiExe -ArgumentList $guiArguments `
        -WorkingDirectory $repo -PassThru
    Start-Sleep -Milliseconds 1500
    if ($gui.HasExited) {
        Write-Warning "The GUI exited with code $($gui.ExitCode). Check the Windows event log or run it from a terminal."
    }
}

Write-Host ''
Write-Host "Server:  ${ServerHost}:${Port}  (PID $($server.Id), spool '$SpoolDir')"
Write-Host "CLI:     $CliUser in a new window"
if (-not $NoGui) {
    Write-Host "GUI:     $GuiUser in a new window"
}
Write-Host ''
Write-Host 'Press Ctrl+C in the server window to stop. Close the client windows to leave.'
