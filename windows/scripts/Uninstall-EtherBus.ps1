#Requires -Version 5.1
<#
.SYNOPSIS
Uninstalls MSI-managed EtherBus while retaining pairing state and installed drivers.
#>
[CmdletBinding(SupportsShouldProcess)]
param([switch]$Quiet)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$installer = New-Object -ComObject WindowsInstaller.Installer
$related = $null
try {
    $related = $installer.RelatedProducts('{E7B4C910-6A22-4F58-B8D3-2F49E1C0A111}')
    $products = @($related | ForEach-Object { [Guid]::Parse($_).ToString('B') })
}
finally {
    if ($null -ne $related) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($related) }
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
}
if ($products.Count -ne 1) {
    throw 'A single MSI-managed EtherBus installation was not found. Use Installed Apps or the legacy migration procedure in docs\PACKAGING.md.'
}

if ($PSCmdlet.ShouldProcess($products[0], 'Uninstall EtherBus with Windows Installer')) {
    $arguments = '/x {0} /norestart' -f $products[0]
    if ($Quiet) { $arguments += ' /qn' }
    $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\msiexec.exe') -ArgumentList $arguments -PassThru -Wait
    try {
        $code = $process.ExitCode
        if ($code -eq 3010) { Write-Warning 'Uninstallation succeeded. Restart Windows to complete cleanup.' }
        elseif ($code -ne 0) { throw "Windows Installer failed with exit code $code." }
        exit $code
    }
    finally { $process.Dispose() }
}
