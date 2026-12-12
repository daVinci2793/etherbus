#Requires -Version 5.1
<#
.SYNOPSIS
Installs or upgrades EtherBus using a locally downloaded release MSI.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$MsiPath,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $MsiPath) {
    $packages = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'EtherBus-*-win-x64.msi' -File)
    if ($packages.Count -ne 1) {
        throw 'Download the EtherBus release MSI and pass -MsiPath, or place exactly one release MSI beside this script.'
    }
    $MsiPath = $packages[0].FullName
}
$package = Get-Item -LiteralPath $MsiPath
if ($package.PSIsContainer -or $package.Extension -ne '.msi') { throw 'MsiPath must identify an MSI file.' }

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $view = $record = $null
try {
    $database = $installer.OpenDatabase($package.FullName, 0)
    $view = $database.OpenView('SELECT `Value` FROM `Property` WHERE `Property` = ''UpgradeCode''')
    $view.Execute()
    $record = $view.Fetch()
    if (-not $record -or $record.StringData(1) -ne '{E7B4C910-6A22-4F58-B8D3-2F49E1C0A111}') {
        throw 'The selected MSI is not an EtherBus package.'
    }
}
finally {
    foreach ($comObject in @($record, $view, $database, $installer)) {
        if ($null -ne $comObject) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($comObject) }
    }
}

if ($PSCmdlet.ShouldProcess($package.FullName, 'Install EtherBus with Windows Installer')) {
    $arguments = '/i "{0}" /norestart' -f $package.FullName
    if ($Quiet) { $arguments += ' /qn' }
    $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\msiexec.exe') -ArgumentList $arguments -PassThru -Wait
    try {
        $code = $process.ExitCode
        if ($code -eq 3010) { Write-Warning 'Installation succeeded. Restart Windows to complete driver setup.' }
        elseif ($code -ne 0) { throw "Windows Installer failed with exit code $code." }
        exit $code
    }
    finally { $process.Dispose() }
}
