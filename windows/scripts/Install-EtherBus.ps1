#Requires -Version 5.1
<#
.SYNOPSIS
Installs or upgrades EtherBus using a locally downloaded release MSI.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$MsiPath,
    [string]$ExpectedSha256,
    [switch]$AllowUnsigned,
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
if ($package.PSIsContainer -or $package.Extension -ne '.msi') {
    throw 'MsiPath must identify an MSI file.'
}
if (($package.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'MsiPath must not be a reparse point or symbolic link.'
}

$msiStream = [System.IO.File]::Open(
    $package.FullName,
    [System.IO.FileMode]::Open,
    [System.IO.FileAccess]::Read,
    [System.IO.FileShare]::Read)

try {
    $hashVerified = $false
    if (-not [string]::IsNullOrWhiteSpace($ExpectedSha256)) {
        $normalizedExpected = $ExpectedSha256.Trim()
        if ($normalizedExpected -notmatch '^[0-9A-Fa-f]{64}$') {
            throw 'ExpectedSha256 must be a 64-character hexadecimal SHA-256 digest.'
        }
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        try {
            $msiStream.Position = 0
            $actualHash = [System.BitConverter]::ToString($sha256.ComputeHash($msiStream)).Replace('-', '')
        }
        finally {
            $sha256.Dispose()
        }
        if (-not [System.String]::Equals($actualHash, $normalizedExpected, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "MSI SHA-256 mismatch. Expected $normalizedExpected, got $actualHash."
        }
        $hashVerified = $true
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $package.FullName
    switch ($signature.Status) {
        'Valid' {
            # Authenticode signature verified.
        }
        'NotSigned' {
            if ($hashVerified) {
                Write-Warning "MSI package '$($package.Name)' is not Authenticode-signed; proceeding because -ExpectedSha256 matched."
            }
            elseif ($AllowUnsigned) {
                Write-Warning "MSI package '$($package.Name)' is not Authenticode-signed; proceeding because -AllowUnsigned was specified."
            }
            elseif ($WhatIfPreference) {
                Write-Warning "MSI package '$($package.Name)' is not Authenticode-signed. Provide -ExpectedSha256 or -AllowUnsigned to install unsigned local builds."
            }
            else {
                Write-Warning "MSI package '$($package.Name)' is not Authenticode-signed."
                if ($Quiet) {
                    throw 'Refusing unattended install of an unsigned MSI without -ExpectedSha256 or -AllowUnsigned.'
                }
                $confirmation = Read-Host 'Type YES to proceed with installing this unsigned MSI'
                if ($confirmation -cne 'YES') {
                    throw 'Installation cancelled because the MSI is not Authenticode-signed.'
                }
            }
        }
        default {
            throw "MSI Authenticode signature verification failed ($($signature.Status)): $($signature.StatusMessage)"
        }
    }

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
}
finally {
    $msiStream.Dispose()
}
