#Requires -RunAsAdministrator
<#
.SYNOPSIS
Installs EtherBus into C:\Program Files\EtherBus, installs the usbip-win2 VHCI driver,
registers and starts EtherBusService (Session 0), and creates a Start Menu shortcut.
#>
$ErrorActionPreference = "Stop"
$SourceDir = $PSScriptRoot
$InstallDir = Join-Path $env:ProgramFiles "EtherBus"

Write-Host "=== Installing EtherBus to $InstallDir ===" -ForegroundColor Cyan

# Stop existing service/UI cleanly if upgrading
$existingSvc = Get-Service -Name "EtherBusService" -ErrorAction SilentlyContinue
if ($existingSvc -and $existingSvc.Status -ne "Stopped") {
    Write-Host "Stopping existing EtherBusService..."
    Stop-Service -Name "EtherBusService" -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
}

New-Item -ItemType Directory -Force -Path $InstallDir, (Join-Path $InstallDir "drivers") | Out-Null

foreach ($f in @("EtherBus.Service.exe", "EtherBus.UI.exe", "HIDMaestro.Core.dll", "usbip.exe", "libusbip.dll", "resources.dll", "devnode.exe", "usb.ids", "LICENSE", "Uninstall-EtherBus.ps1")) {
    $src = Join-Path $SourceDir $f
    if (Test-Path $src) { Copy-Item $src $InstallDir -Force }
}
Copy-Item (Join-Path $SourceDir "drivers\*") (Join-Path $InstallDir "drivers") -Force

# Install signed usbip-win2 UDE virtual hub driver
Write-Host "=== Installing usbip-win2 VHCI Driver ===" -ForegroundColor Cyan
$udeInf = Join-Path $InstallDir "drivers\usbip2_ude.inf"
$devnode = Join-Path $InstallDir "devnode.exe"
pnputil.exe /add-driver $udeInf /install
$existingHub = Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains "ROOT\USBIP_WIN2\UDE" }
if (-not $existingHub) {
    & $devnode install $udeInf "ROOT\USBIP_WIN2\UDE"
} else {
    Write-Host "ROOT\USBIP_WIN2\UDE virtual hub already present." -ForegroundColor Green
}

# Disable usbip-win2 blind kernel BusId retries so EtherBusService HardwareId reconciler owns reconnects
$udeParams = "HKLM:\SYSTEM\CurrentControlSet\Services\usbip2_ude\Parameters"
if (Test-Path $udeParams) {
    Set-ItemProperty -Path $udeParams -Name "ReattachMaxAttempts" -Value 0 -Type DWord -ErrorAction SilentlyContinue
}

# Register and start Session 0 Windows Service
Write-Host "=== Registering EtherBusService (Session 0) ===" -ForegroundColor Cyan
$svcExe = Join-Path $InstallDir "EtherBus.Service.exe"
if (-not $existingSvc) {
    & $svcExe --install
    if ($LASTEXITCODE -ne 0) { throw "Failed to register EtherBusService" }
}
Start-Service -Name "EtherBusService"
Start-Sleep -Seconds 2
Get-Service -Name "EtherBusService" | Format-Table Name, Status, StartType -AutoSize

# Create Start Menu shortcut
$shortcutPath = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\EtherBus.lnk"
$wshell = New-Object -ComObject WScript.Shell
$shortcut = $wshell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = Join-Path $InstallDir "EtherBus.UI.exe"
$shortcut.WorkingDirectory = $InstallDir
$shortcut.Description = "EtherBus - Open-Source USB over IP"
$shortcut.Save()

Write-Host "EtherBus installed successfully! Launch 'EtherBus' from the Start Menu." -ForegroundColor Green
