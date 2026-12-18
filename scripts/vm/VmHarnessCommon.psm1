# Shared helpers for deterministic Hyper-V Linux and Windows test VM harnesses.
Set-StrictMode -Version Latest

function Assert-ElevatedAdministrator {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Hyper-V VM harness requires an elevated Administrator PowerShell session."
    }
    if (-not (Get-Module -ListAvailable Hyper-V)) {
        throw "Hyper-V PowerShell module is not installed. Enable the Hyper-V feature on Windows."
    }
    Import-Module Hyper-V -ErrorAction Stop
}

function Get-HarnessRoot {
    $repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $root = Join-Path $repoRoot ".vm-harness"
    if (-not (Test-Path $root)) {
        New-Item -ItemType Directory -Force -Path $root | Out-Null
    }
    return $root
}

function Get-VmHarnessStatePath {
    return (Join-Path (Get-HarnessRoot) "state.json")
}

function Get-VmHarnessState {
    $path = Get-VmHarnessStatePath
    if (-not (Test-Path $path)) {
        return [PSCustomObject]@{ linux = $null; windows = $null }
    }
    $raw = Get-Content $path -Raw
    if ([string]::IsNullOrWhiteSpace($raw)) {
        return [PSCustomObject]@{ linux = $null; windows = $null }
    }
    $obj = $raw | ConvertFrom-Json
    if (-not ($obj.PSObject.Properties.Name -contains "linux")) { $obj | Add-Member -NotePropertyName linux -NotePropertyValue $null }
    if (-not ($obj.PSObject.Properties.Name -contains "windows")) { $obj | Add-Member -NotePropertyName windows -NotePropertyValue $null }
    return $obj
}

function Save-VmHarnessState([object]$State) {
    $path = Get-VmHarnessStatePath
    $State | ConvertTo-Json -Depth 6 | Set-Content -Path $path -Encoding UTF8
}

function Set-OwnerOnlyAcl([string]$Path) {
    $acl = New-Object System.Security.AccessControl.FileSecurity
    $acl.SetAccessRuleProtection($true, $false)
    $user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        $user,
        [System.Security.AccessControl.FileSystemRights]::FullControl,
        [System.Security.AccessControl.AccessControlType]::Allow)
    $acl.AddAccessRule($rule)
    Set-Acl -Path $Path -AclObject $acl
}

function Protect-HarnessSecret([string]$PlainText, [string]$Path) {
    $dir = Split-Path $Path -Parent
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $sec = ConvertTo-SecureString $PlainText -AsPlainText -Force
    $enc = ConvertFrom-SecureString $sec
    Set-Content -Path $Path -Value $enc -NoNewline -Encoding ASCII
    Set-OwnerOnlyAcl $Path
}

function Unprotect-HarnessSecret([string]$Path) {
    if (-not (Test-Path $Path)) { throw "Protected secret not found at '$Path'." }
    return (Get-Content $Path -Raw | ConvertTo-SecureString)
}

function New-IsoFromDirectory {
    <#
    .SYNOPSIS
    Creates a deterministic ISO-9660 + Joliet image from a directory using Windows's built-in IMAPI2FS COM API
    (zero third-party mkisofs/oscdimg dependencies). Works for Linux cloud-init NoCloud (cidata) and Windows Gen 2 Autounattend.
    #>
    param(
        [Parameter(Mandatory)][string]$SourceDirectory,
        [Parameter(Mandatory)][string]$IsoPath,
        [Parameter(Mandatory)][string]$VolumeLabel
    )

    if (-not (Test-Path $SourceDirectory)) {
        throw "Source directory '$SourceDirectory' does not exist."
    }
    $outDir = Split-Path $IsoPath -Parent
    if ($outDir -and -not (Test-Path $outDir)) {
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    }
    if (Test-Path $IsoPath) {
        Remove-Item $IsoPath -Force
    }

    if (-not ("EtherBusIsoWriter" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

public static class EtherBusIsoWriter
{
    public static void WriteIStreamToFile(object comStream, string targetPath)
    {
        IStream stream = (IStream)comStream;
        byte[] buffer = new byte[65536];
        IntPtr bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            using (FileStream fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                while (true)
                {
                    stream.Read(buffer, buffer.Length, bytesReadPtr);
                    int read = Marshal.ReadInt32(bytesReadPtr);
                    if (read <= 0) break;
                    fs.Write(buffer, 0, read);
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(bytesReadPtr);
            Marshal.ReleaseComObject(stream);
        }
    }
}
"@
    }

    $fsi = New-Object -ComObject IMAPI2FS.MsftFileSystemImage
    try {
        # FsiFileSystemISO9660 (1) | FsiFileSystemJoliet (2)
        $fsi.FileSystemsToCreate = 3
        $fsi.VolumeName = $VolumeLabel
        $fsi.Root.AddTree($SourceDirectory, $false)
        $result = $fsi.CreateResultImage()
        try {
            [EtherBusIsoWriter]::WriteIStreamToFile($result.ImageStream, $IsoPath)
        } finally {
            [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($result)
        }
    } finally {
        [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($fsi)
    }
}

function Get-HarnessVmById([string]$VmId) {
    if ([string]::IsNullOrWhiteSpace($VmId)) { return $null }
    return (Get-VM -Id ([Guid]$VmId) -ErrorAction SilentlyContinue)
}

function Wait-VmIpv4Address {
    param(
        [Parameter(Mandatory)][Guid]$VmId,
        [int]$TimeoutSeconds = 180
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $vm = Get-VM -Id $VmId -ErrorAction Stop
        $adapters = Get-VMNetworkAdapter -VM $vm
        foreach ($nic in $adapters) {
            foreach ($ip in $nic.IPAddresses) {
                if ($ip -match '^\d{1,3}(\.\d{1,3}){3}$' -and $ip -notlike '169.254.*' -and $ip -notlike '127.*') {
                    return $ip
                }
            }
            # Fallback when hyperv-daemons KVP is not yet installed: match VM MAC in host ARP/neighbor cache.
            if ($nic.MacAddress -and $nic.MacAddress.Length -eq 12) {
                $macFormatted = ($nic.MacAddress -replace '(.{2})(?=.)', '$1-').ToUpperInvariant()
                $neighbor = Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                    Where-Object { $_.LinkLayerAddress -and $_.LinkLayerAddress.ToUpperInvariant() -eq $macFormatted -and $_.IPAddress -notlike '169.254.*' -and $_.State -ne 'Unreachable' } |
                    Select-Object -First 1
                if ($neighbor) {
                    return $neighbor.IPAddress
                }
            }
        }
        Start-Sleep -Seconds 2
    }
    throw "Timed out after ${TimeoutSeconds}s waiting for Hyper-V VM ($VmId) IPv4 address."
}

function Send-VmBootKeyPress {
    <#
    .SYNOPSIS
    Sends Enter/Space keystrokes via Hyper-V WMI Msvm_Keyboard so Gen 2 UEFI bootloaders
    ("Press any key to boot from CD or DVD...") proceed unattended.
    #>
    param(
        [Parameter(Mandatory)][Guid]$VmId,
        [int]$DurationSeconds = 10
    )
    $vmGuidStr = $VmId.ToString()
    $cs = Get-CimInstance -Namespace "root\virtualization\v2" -ClassName Msvm_ComputerSystem -Filter "Name='$vmGuidStr'" -ErrorAction SilentlyContinue
    if (-not $cs) { return }
    $kb = Get-CimAssociatedInstance -InputObject $cs -ResultClassName Msvm_Keyboard -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $kb) { return }
    for ($i = 0; $i -lt $DurationSeconds; $i++) {
        try {
            Invoke-CimMethod -InputObject $kb -MethodName TypeKey -Arguments @{ keyCode = [uint32]0x0D } -ErrorAction SilentlyContinue | Out-Null
            Invoke-CimMethod -InputObject $kb -MethodName TypeKey -Arguments @{ keyCode = [uint32]0x20 } -ErrorAction SilentlyContinue | Out-Null
        } catch {}
        Start-Sleep -Seconds 1
    }
}

function Stop-HarnessVmCleanly {
    param(
        [Parameter(Mandatory)][Guid]$VmId,
        [int]$TimeoutSeconds = 60
    )
    $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
    if (-not $vm -or $vm.State -eq "Off") { return }
    try {
        Stop-VM -VM $vm -Force -Confirm:$false -ErrorAction SilentlyContinue
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        while ((Get-Date) -lt $deadline) {
            if ((Get-VM -Id $VmId).State -eq "Off") { return }
            Start-Sleep -Seconds 2
        }
    } catch {}
    Stop-VM -VM $vm -TurnOff -Force -Confirm:$false -ErrorAction SilentlyContinue
}

function Restore-HarnessCheckpoint {
    param(
        [Parameter(Mandatory)][Guid]$VmId,
        [Parameter(Mandatory)][string]$CheckpointName
    )
    $vm = Get-VM -Id $VmId -ErrorAction Stop
    $snap = Get-VMSnapshot -VM $vm -Name $CheckpointName -ErrorAction Stop
    if ($vm.State -ne "Off") {
        Stop-VM -VM $vm -TurnOff -Force
    }
    Restore-VMSnapshot -VMSnapshot $snap -Confirm:$false
}

Export-ModuleMember -Function @(
    "Assert-ElevatedAdministrator",
    "Get-HarnessRoot",
    "Get-VmHarnessState",
    "Save-VmHarnessState",
    "Set-OwnerOnlyAcl",
    "Protect-HarnessSecret",
    "Unprotect-HarnessSecret",
    "New-IsoFromDirectory",
    "Get-HarnessVmById",
    "Wait-VmIpv4Address",
    "Send-VmBootKeyPress",
    "Stop-HarnessVmCleanly",
    "Restore-HarnessCheckpoint"
)
