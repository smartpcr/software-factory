<#
.SYNOPSIS
  Installs, removes or shows the sign-in entry that starts Forge after a reboot.

.DESCRIPTION
  Forge.Api and the Forge UI are ordinary processes in the operator's session,
  so a reboot (a Windows Update restart, for example) ends them and nothing
  brings them back: every story stops until someone starts Forge by hand.
  harness:DSH-M5 lost about 6 hours on 2026-12-09 and 5 hours on 2026-12-11
  this way.

  -Install adds one entry to the current user's sign-in programs
  (HKCU\Software\Microsoft\Windows\CurrentVersion\Run, no administrator rights
  needed). At each sign-in it runs "run-forge-ui.ps1 -Resume", which starts
  only what is not running, from the binaries already built, and shows no UAC
  prompt. Signing in while Forge is running therefore changes nothing.

  The entry runs when the user signs in. A reboot that nobody signs in after
  still leaves Forge down until the next sign-in, unless Windows signs the user
  in again by itself after an update restart (Settings > Accounts > Sign-in
  options > "Use my sign-in info to automatically finish setting up after an
  update").

  The launcher writes what it did to forge-launcher-transcript.log in the
  repository root.

.PARAMETER Install
  Add or refresh the sign-in entry for the current user.

.PARAMETER Uninstall
  Remove the sign-in entry.

.PARAMETER Status
  Show whether the entry is installed and what it runs (the default action).

.EXAMPLE
  .\scripts\forge-autostart.ps1 -Install
  .\scripts\forge-autostart.ps1 -Status
  .\scripts\forge-autostart.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [switch]$Install,
    [switch]$Uninstall,
    [switch]$Status
)

$ErrorActionPreference = 'Stop'

$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$EntryName = 'ForgeAutostart'
$Launcher = Join-Path $PSScriptRoot 'run-forge-ui.ps1'

if ($Install -and $Uninstall) { throw 'Use -Install or -Uninstall, not both.' }

function Get-AutostartCommand {
    (Get-ItemProperty -Path $RunKey -Name $EntryName -ErrorAction SilentlyContinue).$EntryName
}

if ($Install) {
    if (-not (Test-Path $Launcher)) { throw "Launcher not found: $Launcher" }
    # The launcher needs PowerShell 7 (it reads each process's command line).
    $pwsh = (Get-Command pwsh -ErrorAction SilentlyContinue).Source
    if (-not $pwsh) { throw 'PowerShell 7 (pwsh.exe) was not found on PATH.' }
    $command = '"{0}" -NoProfile -WindowStyle Hidden -File "{1}" -Resume' -f $pwsh, $Launcher
    # Windows ignores a sign-in entry longer than 260 characters.
    if ($command.Length -gt 260) { throw "The sign-in command is $($command.Length) characters; Windows runs at most 260." }
    Set-ItemProperty -Path $RunKey -Name $EntryName -Value $command -Type String
    Write-Host "✅ Forge starts at sign-in for $env:USERNAME when it is not running." -ForegroundColor Green
    Write-Host "   $command" -ForegroundColor Gray
    return
}

if ($Uninstall) {
    if (Get-AutostartCommand) {
        Remove-ItemProperty -Path $RunKey -Name $EntryName
        Write-Host '✅ Sign-in entry removed. Forge no longer starts at sign-in.' -ForegroundColor Green
    } else {
        Write-Host 'No sign-in entry to remove.' -ForegroundColor Gray
    }
    return
}

$current = Get-AutostartCommand
if ($current) {
    Write-Host 'Forge autostart: ✅ installed (runs at sign-in)' -ForegroundColor Green
    Write-Host "   $current" -ForegroundColor Gray
    if ($current -notlike "*$Launcher*") {
        Write-Host "   ⚠ It points at a different checkout than this one ($Launcher). Run -Install to refresh it." -ForegroundColor Yellow
    }
} else {
    Write-Host 'Forge autostart: ⛔ not installed. Run -Install to start Forge at sign-in.' -ForegroundColor Yellow
}