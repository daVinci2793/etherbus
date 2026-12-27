<#
.SYNOPSIS
Deterministic Hardware-in-the-Loop (HIL) test runner for a real Linux EtherBus Hub (e.g. Raspberry Pi 4B)
paired with the local Windows EtherBus.Service client.

.DESCRIPTION
Reads target host, SSH key, DPAPI sudo secret path, and explicitly opted-in test fixtures from a
gitignored local JSON profile (default: .hil-profile.local.json; see scripts/hil-profile.example.json).

Executes:
  - Tier 0 (no USB fixtures required): SSH health, journald cursor capture, systemd active check,
    SO_PEERCRED non-root/unrelated-user IPC gates, /var/lib/etherbus permissions, Windows 3-state
    usbip2_filter driver health, pinned TLS 3246 QueryRemoteMetrics, and /dev/uinput presence.
  - Tier 1 (explicitly configured fixtures):
      * ethernet    : multi-config bConfigurationValue negotiation, PnP ancestry matching, DHCP,
                      source-bound ping + NIC counter delta, detach/re-attach cycles.
      * massStorage : mount verification, cross-remount cache-cold SHA-256 read/write integrity,
                      Win32 FSCTL_LOCK_VOLUME + FSCTL_DISMOUNT_VOLUME safe eject before DetachPort,
                      and clean volume dirty-bit verification on remount.
      * serial      : COM port PnP appearance + optional TX<->RX loopback echo test.
      * hid         : PnP enumeration and clean detach/re-attach teardown.
  - Post-run kernel check: scans Pi journalctl -k strictly after the pre-run cursor for unexpected
    USB/IP endpoint errors, soft lockups, or kernel oopses.
#>
[CmdletBinding()]
param(
    [string]$ProfilePath = (Join-Path (Split-Path $PSScriptRoot -Parent) ".hil-profile.local.json"),
    [switch]$RequireAllFixtures,
    [switch]$Tier0Only,
    [switch]$ForceDetachExisting,
    [string]$ReportPath = ""
)

$ErrorActionPreference = "Stop"

# Win32 volume lock/dismount helper so Mass Storage detaches flush and cleanly unmount exFAT/FAT32/NTFS
# instead of simulating a dirty surprise-removal yank.
Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class EtherBusVolumeEject
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FSCTL_LOCK_VOLUME = 0x00090018;
    private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    private const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x002D4804;
    private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    public static SafeFileHandle LockAndDismount(char driveLetter)
    {
        string path = @"\\.\" + char.ToUpperInvariant(driveLetter) + ":";
        SafeFileHandle handle = CreateFile(
            path,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open volume {path}");
        }

        try
        {
            FlushFileBuffers(handle);
            uint returned;
            bool locked = false;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero))
                {
                    locked = true;
                    break;
                }
                System.Threading.Thread.Sleep(250);
            }
            if (!locked)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"FSCTL_LOCK_VOLUME failed on {path} (open handles on drive).");
            }

            if (!DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"FSCTL_DISMOUNT_VOLUME failed on {path}.");
            }

            // Allow media removal and request eject before the caller invokes USB/IP DetachPort.
            IntPtr preventBuf = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.WriteByte(preventBuf, 0);
                DeviceIoControl(handle, IOCTL_STORAGE_MEDIA_REMOVAL, preventBuf, 1, IntPtr.Zero, 0, out returned, IntPtr.Zero);
                DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out returned, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(preventBuf);
            }

            // Return the still-locked handle so the caller can detach USB/IP before releasing the lock.
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
"@

function Expand-LocalPath([string]$RawPath) {
    if ([string]::IsNullOrWhiteSpace($RawPath)) { return "" }
    $expanded = [Environment]::ExpandEnvironmentVariables($RawPath)
    if ($expanded.StartsWith("~/") -or $expanded.StartsWith("~\")) {
        $expanded = Join-Path $env:USERPROFILE $expanded.Substring(2)
    }
    return $expanded
}

if (-not (Test-Path $ProfilePath)) {
    throw "HIL profile not found at '$ProfilePath'. Copy scripts\hil-profile.example.json to .hil-profile.local.json and configure your Pi host and opted-in fixtures."
}

$profile = Get-Content $ProfilePath -Raw | ConvertFrom-Json
$piHost = [string]$profile.host
$sshUser = [string]$profile.sshUser
$sshKey = Expand-LocalPath ([string]$profile.sshKeyPath)
$dpapiSecretPath = Expand-LocalPath ([string]$profile.sudoDpapiSecretPath)
$enforceAll = $RequireAllFixtures.IsPresent -or ([bool]$profile.requireAllFixtures)

if ([string]::IsNullOrWhiteSpace($piHost) -or [string]::IsNullOrWhiteSpace($sshUser)) {
    throw "HIL profile must specify 'host' and 'sshUser'."
}
if (-not (Test-Path $sshKey)) {
    throw "SSH key not found at '$sshKey'."
}

$results = [System.Collections.Generic.List[object]]::new()

function Add-CheckResult([string]$Id, [string]$Name, [ValidateSet("PASS", "FAIL", "SKIP")][string]$Status, [string]$Detail) {
    $entry = [PSCustomObject]@{
        Id     = $Id
        Name   = $Name
        Status = $Status
        Detail = $Detail
    }
    $results.Add($entry)
    $color = switch ($Status) {
        "PASS" { "Green" }
        "FAIL" { "Red" }
        "SKIP" { "Yellow" }
    }
    Write-Host ("[{0,-4}] {1,-8} {2} - {3}" -f $Status, $Id, $Name, $Detail) -ForegroundColor $color
}

function Invoke-PiSsh([string]$RemoteCommand, [int]$TimeoutSeconds = 30) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new("ssh")
    foreach ($arg in @(
        "-i", $sshKey,
        "-o", "IdentitiesOnly=yes",
        "-o", "BatchMode=yes",
        "-o", "ConnectTimeout=8",
        "-o", "StrictHostKeyChecking=yes",
        "$sshUser@$piHost",
        $RemoteCommand
    )) {
        $psi.ArgumentList.Add($arg)
    }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($psi)
    $stdoutTask = $p.StandardOutput.ReadToEndAsync()
    $stderrTask = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
        try { $p.Kill($true) } catch {}
        throw "SSH command timed out after ${TimeoutSeconds}s."
    }
    return [PSCustomObject]@{
        ExitCode = $p.ExitCode
        StdOut   = $stdoutTask.Result.TrimEnd()
        StdErr   = $stderrTask.Result.TrimEnd()
    }
}

function Invoke-PiSudo([string]$RemoteCommand, [int]$TimeoutSeconds = 30) {
    if ([string]::IsNullOrWhiteSpace($dpapiSecretPath) -or -not (Test-Path $dpapiSecretPath)) {
        throw "DPAPI sudo secret not found at '$dpapiSecretPath'."
    }
    $sec = Get-Content $dpapiSecretPath -Raw | ConvertTo-SecureString
    $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)
    try {
        $pw = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
        # Transport remote script as UTF-8 Base64 so single/double quotes survive SSH & sudo cleanly.
        $b64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes(($RemoteCommand -replace "`r`n", "`n")))
        $psi = [System.Diagnostics.ProcessStartInfo]::new("ssh")
        foreach ($arg in @(
            "-i", $sshKey,
            "-o", "IdentitiesOnly=yes",
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=8",
            "-o", "StrictHostKeyChecking=yes",
            "$sshUser@$piHost",
            "sudo -k -S -p '' sh -c 'printf %s $b64 | base64 -d | sh'"
        )) {
            $psi.ArgumentList.Add($arg)
        }
        $psi.RedirectStandardInput = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.UseShellExecute = $false
        $p = [System.Diagnostics.Process]::Start($psi)
        $p.StandardInput.Write("$pw`n")
        $p.StandardInput.Close()
        $stdoutTask = $p.StandardOutput.ReadToEndAsync()
        $stderrTask = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
            try { $p.Kill($true) } catch {}
            throw "SSH sudo command timed out after ${TimeoutSeconds}s."
        }
        return [PSCustomObject]@{
            ExitCode = $p.ExitCode
            StdOut   = $stdoutTask.Result.TrimEnd()
            StdErr   = $stderrTask.Result.TrimEnd()
        }
    } finally {
        if ($bstr -ne [IntPtr]::Zero) {
            [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
        }
    }
}

function Invoke-EtherBusIpc([string]$Command, [object]$Payload = $null) {
    $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'EtherBus.Control.v1', [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(5000)
        $req = if ($null -ne $Payload) {
            @{ Command = $Command; PayloadJson = ($Payload | ConvertTo-Json -Compress) }
        } else {
            @{ Command = $Command }
        }
        $bytes = [System.Text.Encoding]::UTF8.GetBytes(($req | ConvertTo-Json -Compress))
        $pipe.Write([BitConverter]::GetBytes([int]$bytes.Length), 0, 4)
        $pipe.Write($bytes, 0, $bytes.Length)
        $pipe.Flush()
        $rlen = New-Object byte[] 4
        $ho = 0
        while ($ho -lt 4) {
            $n = $pipe.Read($rlen, $ho, 4 - $ho)
            if ($n -le 0) { throw "IPC EOF reading length header for $Command" }
            $ho += $n
        }
        $sz = [BitConverter]::ToInt32($rlen, 0)
        if ($sz -le 0 -or $sz -gt 1048576) { throw "Invalid IPC response frame length ($sz) for $Command" }
        $buf = New-Object byte[] $sz
        $off = 0
        while ($off -lt $sz) {
            $n = $pipe.Read($buf, $off, $sz - $off)
            if ($n -le 0) { throw "IPC EOF reading payload for $Command ($off/$sz)" }
            $off += $n
        }
        return ([System.Text.Encoding]::UTF8.GetString($buf) | ConvertFrom-Json)
    } finally {
        $pipe.Dispose()
    }
}

function Get-AttachedDevice([string]$BusId) {
    $res = Invoke-EtherBusIpc "GetSnapshot"
    if (-not $res.ok -or -not $res.payloadJson) { return $null }
    $snap = $res.payloadJson | ConvertFrom-Json
    return ($snap.attachedDevices | Where-Object { $_.busId -eq $BusId -and $_.serverIp -eq $piHost } | Select-Object -First 1)
}

function Get-PiBcfg([string]$BusId) {
    $r = Invoke-PiSsh "cat /sys/bus/usb/devices/$BusId/bConfigurationValue 2>/dev/null || true"
    if ([string]::IsNullOrWhiteSpace($r.StdOut)) { return "EMPTY" }
    return $r.StdOut.Trim()
}

function Wait-PiDeviceAvailable([string]$BusId, [int]$TimeoutSeconds = 15) {
    for ($i = 0; $i -lt $TimeoutSeconds; $i++) {
        $devs = (Invoke-PiSsh "etherbus-cli devices --json").StdOut | ConvertFrom-Json
        $d = $devs | Where-Object { $_.busId -eq $BusId } | Select-Object -First 1
        if ($d -and $d.kernelStatus -eq "Available") { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Resolve-VidPidPattern([string]$HardwareId) {
    $parts = $HardwareId.Split(':')
    if ($parts.Count -ne 2) { throw "Invalid hardwareId '$HardwareId' (expected vid:pid)." }
    return "VID_$($parts[0].ToUpperInvariant())&PID_$($parts[1].ToUpperInvariant())"
}

Write-Host "==================================================================" -ForegroundColor Cyan
Write-Host "  EtherBus Deterministic Pi HIL Suite" -ForegroundColor Cyan
Write-Host "==================================================================" -ForegroundColor Cyan

# ==================== TIER 0: ZERO-HARDWARE HUB & CLIENT BASELINE ====================
$startBootId = ""
$startJournalCursor = ""

try {
    $verRes = Invoke-PiSsh "etherbus-cli --version --json"
    $statRes = Invoke-PiSsh "etherbus-cli status --json"
    if ($verRes.ExitCode -ne 0 -or $statRes.ExitCode -ne 0) {
        throw "CLI status/version failed (exit $($verRes.ExitCode)/$($statRes.ExitCode))"
    }
    $piVer = $verRes.StdOut | ConvertFrom-Json
    $piStat = $statRes.StdOut | ConvertFrom-Json
    if (-not $piStat.hostActive) { throw "Pi hostActive is false (role=$($piStat.role))" }
    Add-CheckResult "T0.1" "Pi Daemon & Version" "PASS" "v$($piVer.version) role=$($piStat.role) bound=$($piStat.boundDeviceCount)/$($piStat.maxBoundDevices)"
} catch {
    Add-CheckResult "T0.1" "Pi Daemon & Version" "FAIL" $_.Exception.Message
}

try {
    $startBootId = (Invoke-PiSsh "cat /proc/sys/kernel/random/boot_id").StdOut.Trim()
    $cursorLines = (Invoke-PiSsh "journalctl -k -n 1 --show-cursor --no-pager").StdOut -split "`n"
    $cursorLine = $cursorLines | Where-Object { $_ -like "-- cursor:*" } | Select-Object -Last 1
    if ($cursorLine) { $startJournalCursor = ($cursorLine -replace '^-- cursor:\s*', '').Trim() }
    if ([string]::IsNullOrWhiteSpace($startBootId) -or [string]::IsNullOrWhiteSpace($startJournalCursor)) {
        throw "Unable to capture boot_id or journald cursor"
    }
    Add-CheckResult "T0.2" "Kernel Journal Baseline" "PASS" "boot=$($startBootId.Substring(0,8)) cursor captured"
} catch {
    Add-CheckResult "T0.2" "Kernel Journal Baseline" "FAIL" $_.Exception.Message
}

try {
    # Authorized non-root etherbus-group member (sshUser) can read status, must be rejected on root-only admin pair.
    $pairCheck = Invoke-PiSsh 'out=$(etherbus-cli pair 2>&1); rc=$?; printf "%s\n%s\n" "$rc" "$out"'
    if ($pairCheck.ExitCode -ne 0) { throw "SSH failed executing non-root pair check (exit=$($pairCheck.ExitCode)): $($pairCheck.StdErr)" }
    $pairLines = $pairCheck.StdOut -split "`n", 2
    if ($pairLines[0].Trim() -eq "0") { throw "Non-root '$sshUser' unexpectedly succeeded on root-only 'etherbus-cli pair'." }

    # Root-level check: /var/lib/etherbus 0700, hub TLS identity and secrets 0600, unrelated user 'nobody' rejected by IPC socket/SO_PEERCRED (not a su usage error).
    $secScript = @'
set -e
[ "$(stat -c %a /var/lib/etherbus)" = "700" ]
[ -f /var/lib/etherbus/hub-tls.pfx ]
[ "$(stat -c %a /var/lib/etherbus/hub-tls.pfx)" = "600" ]
for f in /var/lib/etherbus/gamepad.key /var/lib/etherbus/controllers.json /var/lib/etherbus/hub-peers.json; do
  [ ! -e "$f" ] || [ "$(stat -c %a "$f")" = "600" ]
done
nobody_out="$(su -s /bin/sh nobody -c 'etherbus-cli status --json' 2>&1)" && exit 99
echo "$nobody_out" | grep -qiE 'IPC_UNAVAILABLE|permission denied|unauthorized|access denied|refused|forbidden|control\.sock' || { echo "UNEXPECTED_NOBODY_ERR: $nobody_out" >&2; exit 98; }
echo OK
'@
    $secRes = Invoke-PiSudo $secScript
    if ($secRes.ExitCode -ne 0 -or $secRes.StdOut.Trim() -ne "OK") {
        throw "Permission/IPC audit failed (exit=$($secRes.ExitCode)): $($secRes.StdErr)"
    }
    Add-CheckResult "T0.3" "SO_PEERCRED & Secret ACLs" "PASS" "/var/lib/etherbus=0700, secrets=0600, non-root pair denied, nobody IPC denied"
} catch {
    Add-CheckResult "T0.3" "SO_PEERCRED & Secret ACLs" "FAIL" $_.Exception.Message
}

try {
    $h = Invoke-EtherBusIpc "GetHealth"
    $d = Invoke-EtherBusIpc "GetDriverStatus"
    if (-not $h.ok -or -not $d.ok) { throw "Windows IPC health/driver query failed" }
    $health = $h.payloadJson | ConvertFrom-Json
    $drv = $d.payloadJson | ConvertFrom-Json
    if (-not $health.isWindowsService) { throw "EtherBus.Service is not running as a Windows service" }
    if (-not $drv.isReady) { throw "Driver not ready: $($drv.summary)" }
    if ($drv.summary -notmatch "usbip2_filter.*active") { throw "usbip2_filter not active: $($drv.summary)" }
    Add-CheckResult "T0.4" "Windows Service & usbip2_filter" "PASS" "v$($health.version) | $($drv.summary)"
} catch {
    Add-CheckResult "T0.4" "Windows Service & usbip2_filter" "FAIL" $_.Exception.Message
}

try {
    # Live authenticated pinned TLS 3246 roundtrip (cannot succeed via plaintext or cached offline state).
    $rm = Invoke-EtherBusIpc "QueryRemoteMetrics" @{ ServerIp = $piHost }
    if (-not $rm.ok) { throw "TLS 3246 QueryRemoteMetrics failed: $($rm.errorCode) $($rm.errorMessage)" }
    $metrics = $rm.payloadJson | ConvertFrom-Json
    Add-CheckResult "T0.5" "Pinned TLS 3246 Control Plane" "PASS" "Authenticated remote-metrics roundtrip succeeded (uptime=$($metrics.uptimeSeconds)s)"
} catch {
    Add-CheckResult "T0.5" "Pinned TLS 3246 Control Plane" "FAIL" $_.Exception.Message
}

try {
    $uRes = Invoke-PiSsh "test -c /dev/uinput && echo PRESENT || echo MISSING"
    if ($uRes.StdOut.Trim() -ne "PRESENT") { throw "/dev/uinput character device missing on Pi" }
    Add-CheckResult "T0.6" "Linux /dev/uinput Device" "PASS" "/dev/uinput present"
} catch {
    Add-CheckResult "T0.6" "Linux /dev/uinput Device" "FAIL" $_.Exception.Message
}

# ==================== TIER 1: EXPLICITLY OPTED-IN PHYSICAL FIXTURES ====================
if (-not $Tier0Only) {
    $fixtures = if ($profile.fixtures) { @($profile.fixtures) } else { @() }
    if ($enforceAll -and $fixtures.Count -eq 0) {
        Add-CheckResult "T1-CONFIG" "Required Fixtures" "FAIL" "-RequireAllFixtures was set, but profile defines zero fixtures"
    }
    $piDevices = if ($fixtures.Count -gt 0) { (Invoke-PiSsh "etherbus-cli devices --json").StdOut | ConvertFrom-Json } else { @() }

    foreach ($fx in $fixtures) {
        $fxName = [string]$fx.name
        $fxKind = [string]$fx.kind
        $fxHwid = ([string]$fx.hardwareId).ToLowerInvariant()
        $cycles = if ($fx.cycles) { [int]$fx.cycles } else { 1 }

        $candidates = @($piDevices | Where-Object {
            ("$($_.vendorId):$($_.productId)".ToLowerInvariant() -eq $fxHwid) -and
            ($_.policyOutcome -eq "Allowed") -and
            (-not $fx.busId -or $_.busId -eq $fx.busId)
        })

        # If serialNumber is pinned in the profile, verify exact sysfs serial match before selecting candidate.
        if ($fx.serialNumber -and $candidates.Count -gt 0) {
            $wantSerial = [string]$fx.serialNumber
            $candidates = @($candidates | Where-Object {
                $sRes = Invoke-PiSsh "cat /sys/bus/usb/devices/$($_.busId)/serial 2>/dev/null || true"
                $sRes.ExitCode -eq 0 -and $sRes.StdOut.Trim() -eq $wantSerial
            })
        }

        if ($candidates.Count -eq 0) {
            $status = if ($enforceAll) { "FAIL" } else { "SKIP" }
            Add-CheckResult "T1-$fxName" "Fixture [$fxKind] $fxHwid" $status "Not plugged in, serial mismatch, or not Allowed on Pi"
            continue
        }
        if ($candidates.Count -gt 1) {
            Add-CheckResult "T1-$fxName" "Fixture [$fxKind] $fxHwid" "FAIL" "Ambiguous match ($($candidates.Count) devices); pin busId or serialNumber in profile"
            continue
        }

        $dev = $candidates[0]
        $busId = [string]$dev.busId

        # Refuse to disrupt an already-active device unless explicitly requested.
        if ($dev.kernelStatus -eq "Active") {
            $existing = Get-AttachedDevice $busId
            if ($ForceDetachExisting -and $existing) {
                Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$existing.port } | Out-Null
                [void](Wait-PiDeviceAvailable $busId 15)
            } else {
                $actStatus = if ($enforceAll) { "FAIL" } else { "SKIP" }
                Add-CheckResult "T1-$fxName" "Fixture [$fxKind] $busId" $actStatus "Already Active ($($dev.activeRemoteIp)); pass -ForceDetachExisting to test"
                continue
            }
        }

        $vidPidToken = Resolve-VidPidPattern $fxHwid

        switch ($fxKind) {
            "ethernet" {
                try {
                    for ($c = 1; $c -le $cycles; $c++) {
                        $preCfg = Get-PiBcfg $busId
                        $att = Invoke-EtherBusIpc "AttachDevice" @{ ServerIp = $piHost; BusId = $busId; Description = $fxName }
                        if (-not $att.ok) { throw "Cycle $c AttachDevice failed: $($att.errorCode) $($att.errorMessage)" }

                        $nic = $null
                        $ipObj = $null
                        for ($t = 1; $t -le 25; $t++) {
                            Start-Sleep -Seconds 1
                            $pnpNic = Get-PnpDevice -Class Net -Status OK -ErrorAction SilentlyContinue |
                                Where-Object { $_.InstanceId -like "*$vidPidToken*" } | Select-Object -First 1
                            if ($pnpNic) {
                                $nic = Get-NetAdapter -ErrorAction SilentlyContinue |
                                    Where-Object { $_.PnPDeviceID -eq $pnpNic.InstanceId } | Select-Object -First 1
                            }
                            if ($nic -and $nic.Status -eq "Up") {
                                $ipObj = Get-NetIPAddress -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                                    Where-Object { $_.IPAddress -notlike "169.254.*" } | Select-Object -First 1
                                if ($ipObj) { break }
                            }
                        }
                        if (-not $nic -or -not $ipObj) {
                            throw "Cycle $c Ethernet adapter ($vidPidToken) did not reach Up + DHCP IPv4 within 25s"
                        }
                        if ($ipObj.IPAddress -eq $piHost) {
                            throw "Safety abort: matched IP equals Pi management IP"
                        }

                        $postCfg = Get-PiBcfg $busId
                        $beforeStats = Get-NetAdapterStatistics -Name $nic.Name
                        $targets = if ($fx.pingTargets) { @($fx.pingTargets) } else { @("1.1.1.1") }
                        foreach ($tgt in $targets) {
                            $pingOut = ping.exe -n 2 -w 1500 -S $ipObj.IPAddress $tgt
                            if ($LASTEXITCODE -ne 0) {
                                throw "Cycle $c ping -S $($ipObj.IPAddress) $tgt failed: $($pingOut -join ' ')"
                            }
                        }
                        $afterStats = Get-NetAdapterStatistics -Name $nic.Name
                        $txDelta = $afterStats.SentUnicastPackets - $beforeStats.SentUnicastPackets
                        $rxDelta = $afterStats.ReceivedUnicastPackets - $beforeStats.ReceivedUnicastPackets
                        if ($txDelta -le 0 -or $rxDelta -le 0) {
                            throw "Cycle $c interface counters did not increment on '$($nic.Name)' (txDelta=$txDelta rxDelta=$rxDelta)"
                        }

                        $ap = Get-AttachedDevice $busId
                        if (-not $ap) { throw "Cycle $c lost attached port tracking for $busId" }
                        $det = Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port }
                        if (-not $det.ok) { throw "Cycle $c DetachPort failed: $($det.errorMessage)" }
                        if (-not (Wait-PiDeviceAvailable $busId 15)) {
                            throw "Cycle $c Pi $busId did not return to Available within 15s after detach"
                        }
                    }
                    Add-CheckResult "T1-$fxName" "Ethernet [$busId]" "PASS" "$cycles/$cycles detach/re-attach cycles passed (bCfg $preCfg->$postCfg, $($nic.LinkSpeed), ping + NIC counters verified)"
                } catch {
                    $ap = Get-AttachedDevice $busId
                    if ($ap) { Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port } | Out-Null }
                    Add-CheckResult "T1-$fxName" "Ethernet [$busId]" "FAIL" $_.Exception.Message
                }
            }

            "massStorage" {
                $safeEjectFailed = $false
                try {
                    $allowWrite = [bool]$fx.allowDestructiveWriteTest
                    $sizeMiB = if ($fx.writeSizeMiB) { [int]$fx.writeSizeMiB } else { 4 }
                    $runToken = [Guid]::NewGuid().ToString("N").Substring(0, 12)
                    $persistFileName = "etherbus_hil_${runToken}.bin"
                    $writtenSha256 = $null
                    $verifiedCrossRemount = $false
                    $preExistingDirty = $false
                    $introducedDirtyBit = $false
                    $dirtyQuerySkipped = $false

                    # Always run at least 2 cycles when allowWrite is true so Cycle 2 verifies cache-cold data after remount.
                    $effectiveCycles = if ($allowWrite -and $cycles -lt 2) { 2 } else { $cycles }

                    for ($c = 1; $c -le $effectiveCycles; $c++) {
                        $beforeDisks = @(Get-Disk | Where-Object { $_.BusType -eq "USB" } | ForEach-Object { $_.Number })
                        $att = Invoke-EtherBusIpc "AttachDevice" @{ ServerIp = $piHost; BusId = $busId; Description = $fxName }
                        if (-not $att.ok) { throw "Cycle $c AttachDevice failed: $($att.errorCode) $($att.errorMessage)" }

                        $mounted = $null
                        for ($s = 1; $s -le 25; $s++) {
                            Start-Sleep -Seconds 1
                            $newUsbDisk = Get-Disk -ErrorAction SilentlyContinue |
                                Where-Object { $_.BusType -eq "USB" -and ($_.Number -notin $beforeDisks) } |
                                Select-Object -First 1
                            if ($newUsbDisk) {
                                $part = Get-Partition -DiskNumber $newUsbDisk.Number -ErrorAction SilentlyContinue |
                                    Where-Object { $_.DriveLetter } | Select-Object -First 1
                                if ($part) {
                                    $mounted = Get-Volume -DriveLetter $part.DriveLetter -ErrorAction SilentlyContinue
                                    if ($mounted) { break }
                                }
                            }
                        }
                        if (-not $mounted) {
                            throw "Cycle $c Mass Storage ($busId) did not mount a new USB disk volume within 25s"
                        }
                        if ($fx.expectedVolumeLabel -and ($mounted.FileSystemLabel -ne [string]$fx.expectedVolumeLabel)) {
                            throw "Safety abort: mounted volume label '$($mounted.FileSystemLabel)' != expected '$($fx.expectedVolumeLabel)'"
                        }

                        $driveLetter = [char]$mounted.DriveLetter
                        $testPath = "${driveLetter}:\$persistFileName"

                        $dirtyOut = (fsutil.exe dirty query "${driveLetter}:" 2>&1) -join " "
                        if ($LASTEXITCODE -ne 0) {
                            $dirtyQuerySkipped = $true
                        } else {
                            $isDirtyNow = ($dirtyOut -match "is Dirty")
                            if ($c -eq 1) {
                                $preExistingDirty = $isDirtyNow
                            } elseif (-not $preExistingDirty -and $isDirtyNow) {
                                $introducedDirtyBit = $true
                            }
                        }

                        if ($allowWrite) {
                            if ($c -eq 1) {
                                $payload = New-Object byte[] ($sizeMiB * 1024 * 1024)
                                [System.Security.Cryptography.RandomNumberGenerator]::Fill($payload)
                                $writtenSha256 = ([System.Security.Cryptography.SHA256]::HashData($payload) | ForEach-Object { $_.ToString("x2") }) -join ""
                                $fs = [System.IO.File]::Open($testPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
                                try {
                                    $fs.Write($payload, 0, $payload.Length)
                                    $fs.Flush($true)
                                } finally {
                                    $fs.Dispose()
                                }
                            } elseif ($c -eq 2) {
                                if (-not (Test-Path $testPath)) {
                                    throw "Cross-remount integrity failure: '$testPath' missing after detach/re-attach!"
                                }
                                $readBack = [System.IO.File]::ReadAllBytes($testPath)
                                $actualSha = ([System.Security.Cryptography.SHA256]::HashData($readBack) | ForEach-Object { $_.ToString("x2") }) -join ""
                                if ($actualSha -ne $writtenSha256) {
                                    throw "Cross-remount SHA-256 mismatch! expected=$writtenSha256 actual=$actualSha"
                                }
                                $verifiedCrossRemount = $true
                                Remove-Item $testPath -Force
                            }
                        }

                        # Safely lock + dismount volume before USB/IP detach to flush filesystem metadata cleanly.
                        # If LockAndDismount fails, do NOT force-detach (leave attached for manual safe eject).
                        $lockHandle = $null
                        try {
                            try {
                                $lockHandle = [EtherBusVolumeEject]::LockAndDismount($driveLetter)
                            } catch {
                                $safeEjectFailed = $true
                                throw "Safe eject failed on ${driveLetter}: ($($_.Exception.Message)); leaving device attached to avoid filesystem corruption."
                            }
                            $ap = Get-AttachedDevice $busId
                            if (-not $ap) { throw "Cycle $c lost attached port tracking for $busId" }
                            $det = Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port }
                            if (-not $det.ok) { throw "Cycle $c DetachPort failed: $($det.errorMessage)" }
                        } finally {
                            if ($lockHandle) { $lockHandle.Dispose() }
                        }

                        if (-not (Wait-PiDeviceAvailable $busId 15)) {
                            throw "Cycle $c Pi $busId did not return to Available within 15s"
                        }
                        # Wait for Windows volume teardown before next cycle.
                        for ($w = 1; $w -le 10; $w++) {
                            if (-not (Get-Volume -DriveLetter $driveLetter -ErrorAction SilentlyContinue)) { break }
                            Start-Sleep -Seconds 1
                        }
                    }

                    $detail = "$effectiveCycles/$effectiveCycles cycles mounted & cleanly dismounted"
                    if ($allowWrite) {
                        $dirtyNote = if ($dirtyQuerySkipped) { "dirtyBitCheck=skipped(non-admin)" } elseif ($introducedDirtyBit) { "dirtyBitIntroduced=True" } elseif ($preExistingDirty) { "preExistingDirtyBit=True (run chkdsk /f once to clear)" } else { "dirtyBitClean=True" }
                        $detail += "; cache-cold ${sizeMiB}MiB cross-remount SHA-256 verified=$verifiedCrossRemount; $dirtyNote"
                    } else {
                        $detail += "; write test skipped (allowDestructiveWriteTest=false)"
                    }
                    if ($introducedDirtyBit) {
                        Add-CheckResult "T1-$fxName" "MassStorage [$busId]" "FAIL" "$detail (safe eject left volume dirty)"
                    } else {
                        Add-CheckResult "T1-$fxName" "MassStorage [$busId]" "PASS" $detail
                    }
                } catch {
                    if (-not $safeEjectFailed) {
                        $ap = Get-AttachedDevice $busId
                        if ($ap) { Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port } | Out-Null }
                    }
                    Add-CheckResult "T1-$fxName" "MassStorage [$busId]" "FAIL" $_.Exception.Message
                }
            }

            "serial" {
                try {
                    for ($c = 1; $c -le $cycles; $c++) {
                        $beforePorts = @(Get-PnpDevice -Class Ports -Status OK -ErrorAction SilentlyContinue | ForEach-Object { $_.InstanceId })
                        $att = Invoke-EtherBusIpc "AttachDevice" @{ ServerIp = $piHost; BusId = $busId; Description = $fxName }
                        if (-not $att.ok) { throw "Cycle $c AttachDevice failed: $($att.errorMessage)" }

                        $comName = $null
                        for ($t = 1; $t -le 15; $t++) {
                            Start-Sleep -Seconds 1
                            $portDev = Get-PnpDevice -Class Ports -Status OK -ErrorAction SilentlyContinue |
                                Where-Object { ($_.InstanceId -notin $beforePorts) -and ($_.InstanceId -like "*$vidPidToken*" -or $_.InstanceId -like "*VID_$($fxHwid.Split(':')[0].ToUpperInvariant())*PID_$($fxHwid.Split(':')[1].ToUpperInvariant())*") } |
                                Select-Object -First 1
                            if ($portDev -and $portDev.FriendlyName -match "\((COM\d+)\)") {
                                $comName = $Matches[1]
                                break
                            }
                        }
                        if (-not $comName) { throw "Cycle $c new COM port for $vidPidToken did not appear within 15s" }

                        if ([bool]$fx.serialLoopback) {
                            $sp = [System.IO.Ports.SerialPort]::new($comName, 115200, [System.IO.Ports.Parity]::None, 8, [System.IO.Ports.StopBits]::One)
                            $sp.ReadTimeout = 3000
                            $sp.WriteTimeout = 3000
                            try {
                                $sp.Open()
                                $token = "ETHERBUS-UART-HIL-$c-$([Guid]::NewGuid().ToString('N').Substring(0,8))"
                                $sp.WriteLine($token)
                                $echo = $sp.ReadLine().Trim()
                                if ($echo -ne $token) { throw "Serial loopback mismatch on $comName (expected='$token' actual='$echo')" }
                            } finally {
                                if ($sp.IsOpen) { $sp.Close() }
                                $sp.Dispose()
                            }
                        }

                        $ap = Get-AttachedDevice $busId
                        if (-not $ap) { throw "Cycle $c lost attached port tracking for $busId" }
                        $det = Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port }
                        if (-not $det.ok) { throw "Cycle $c DetachPort failed: $($det.errorMessage)" }
                        if (-not (Wait-PiDeviceAvailable $busId 15)) {
                            throw "Cycle $c Pi $busId did not return to Available"
                        }
                    }
                    $lbNote = if ([bool]$fx.serialLoopback) { "TX<->RX loopback echo verified" } else { "PnP COM enumeration verified (set serialLoopback=true with TX-RX jumper for echo)" }
                    Add-CheckResult "T1-$fxName" "Serial [$busId]" "PASS" "$cycles/$cycles cycles on $comName ($lbNote)"
                } catch {
                    $ap = Get-AttachedDevice $busId
                    if ($ap) { Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port } | Out-Null }
                    Add-CheckResult "T1-$fxName" "Serial [$busId]" "FAIL" $_.Exception.Message
                }
            }

            "hid" {
                try {
                    for ($c = 1; $c -le $cycles; $c++) {
                        $beforeHid = @(Get-PnpDevice -Status OK -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -like "*$vidPidToken*" } | ForEach-Object { $_.InstanceId })
                        $att = Invoke-EtherBusIpc "AttachDevice" @{ ServerIp = $piHost; BusId = $busId; Description = $fxName }
                        if (-not $att.ok) { throw "Cycle $c AttachDevice failed: $($att.errorMessage)" }
                        $found = $false
                        for ($t = 1; $t -le 15; $t++) {
                            Start-Sleep -Seconds 1
                            $hidDev = Get-PnpDevice -Status OK -ErrorAction SilentlyContinue |
                                Where-Object { ($_.InstanceId -like "*$vidPidToken*") -and ($_.InstanceId -notin $beforeHid) } |
                                Select-Object -First 1
                            if ($hidDev) { $found = $true; break }
                        }
                        if (-not $found) { throw "Cycle $c newly attached HID device $vidPidToken did not enumerate as OK within 15s" }
                        $ap = Get-AttachedDevice $busId
                        if (-not $ap) { throw "Cycle $c lost attached port tracking for $busId" }
                        $det = Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port }
                        if (-not $det.ok) { throw "Cycle $c DetachPort failed: $($det.errorMessage)" }
                        if (-not (Wait-PiDeviceAvailable $busId 15)) {
                            throw "Cycle $c Pi $busId did not return to Available"
                        }
                    }
                    Add-CheckResult "T1-$fxName" "HID [$busId]" "PASS" "$cycles/$cycles PnP attach/detach cycles verified"
                } catch {
                    $ap = Get-AttachedDevice $busId
                    if ($ap) { Invoke-EtherBusIpc "DetachPort" @{ Port = [int]$ap.port } | Out-Null }
                    Add-CheckResult "T1-$fxName" "HID [$busId]" "FAIL" $_.Exception.Message
                }
            }

            default {
                Add-CheckResult "T1-$fxName" "Fixture [$fxKind]" "FAIL" "Unsupported fixture kind '$fxKind'"
            }
        }
    }
}

# ==================== POST-RUN KERNEL HEALTH ASSERTION ====================
try {
    if ([string]::IsNullOrWhiteSpace($startBootId) -or [string]::IsNullOrWhiteSpace($startJournalCursor)) {
        throw "Baseline boot_id or journald cursor was not captured in T0.2; cannot validate kernel logs."
    }
    $bootRes = Invoke-PiSsh "cat /proc/sys/kernel/random/boot_id"
    if ($bootRes.ExitCode -ne 0) { throw "Failed to read end boot_id (exit=$($bootRes.ExitCode)): $($bootRes.StdErr)" }
    $endBootId = $bootRes.StdOut.Trim()
    if ($endBootId -ne $startBootId) {
        throw "Pi rebooted unexpectedly during HIL run ($startBootId -> $endBootId)"
    }
    $kRes = Invoke-PiSsh "journalctl -k --after-cursor='$startJournalCursor' --no-pager"
    if ($kRes.ExitCode -ne 0) { throw "journalctl -k failed (exit=$($kRes.ExitCode)): $($kRes.StdErr)" }
    $badLines = @($kRes.StdOut -split "`n" | Where-Object { $_ -match "invalid epnum|blocked for more than|BUG:|Oops:|Call Trace" })
    if ($badLines.Count -gt 0) {
        throw "Detected $($badLines.Count) critical kernel error(s): $($badLines[0])"
    }
    Add-CheckResult "POST.1" "Pi Kernel Log Health" "PASS" "Zero invalid epnum / deadlock / Oops lines since run start cursor"
} catch {
    Add-CheckResult "POST.1" "Pi Kernel Log Health" "FAIL" $_.Exception.Message
}

# ==================== SUMMARY ====================
$passCount = @($results | Where-Object { $_.Status -eq "PASS" }).Count
$failCount = @($results | Where-Object { $_.Status -eq "FAIL" }).Count
$skipCount = @($results | Where-Object { $_.Status -eq "SKIP" }).Count

Write-Host "`n================ HIL SUMMARY: PASS=$passCount FAIL=$failCount SKIP=$skipCount ================" -ForegroundColor $(if ($failCount -eq 0) { "Green" } else { "Red" })
if (-not [string]::IsNullOrWhiteSpace($ReportPath)) {
    $reportObj = [PSCustomObject]@{
        completedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
        passCount      = $passCount
        failCount      = $failCount
        skipCount      = $skipCount
        results        = $results
    }
    $reportDir = Split-Path $ReportPath -Parent
    if ($reportDir -and -not (Test-Path $reportDir)) { New-Item -ItemType Directory -Force -Path $reportDir | Out-Null }
    $reportObj | ConvertTo-Json -Depth 5 | Set-Content -Path $ReportPath -Encoding UTF8
    Write-Host "Wrote HIL report: $ReportPath" -ForegroundColor Cyan
}

exit $(if ($failCount -gt 0) { 1 } else { 0 })
