#Requires -RunAsAdministrator
<#
.SYNOPSIS
Cleanly stops and uninstalls EtherBusService, removes Start Menu shortcut, and deletes C:\Program Files\EtherBus.
#>
$ErrorActionPreference = "Continue"
$InstallDir = Join-Path $env:ProgramFiles "EtherBus"
$svcExe = Join-Path $InstallDir "EtherBus.Service.exe"

Write-Host "=== Uninstalling EtherBus ===" -ForegroundColor Cyan
if (Test-Path $svcExe) {
    & $svcExe --uninstall
} else {
    sc.exe stop EtherBusService | Out-Null
    sc.exe delete EtherBusService | Out-Null
}
Start-Sleep -Seconds 2

$shortcutPath = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\EtherBus.lnk"
Remove-Item $shortcutPath -Force -ErrorAction SilentlyContinue
Remove-Item $InstallDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "EtherBus uninstalled cleanly." -ForegroundColor Green
