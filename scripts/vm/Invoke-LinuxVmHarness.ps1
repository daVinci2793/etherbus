<#
.SYNOPSIS
Deterministic Hyper-V Debian 13 (Trixie, generic kernel) VM automation for EtherBus Linux testing.

.DESCRIPTION
Codifies every Linux VM requirement so virtual-USB kernel loopback and systemd .deb upgrade tests
run unattended from a golden Hyper-V checkpoint:
  - Uses official debian-13-generic-amd64.qcow2 (NOT genericcloud, which strips dummy_hcd/usbip-host),
    verified against official SHA512SUMS from cloud.debian.org.
  - Converts qcow2 -> dynamic VHDX via local qemu-img or a pinned ephemeral Docker container (--rm).
  - Seeds SSH key, non-root etherbus-user, usbip, iptables, and .NET 10 runtime via a native IMAPI2FS
    NoCloud (cidata) ISO on Hyper-V Gen 2 (Secure Boot: MicrosoftUEFICertificateAuthority).
  - Verifies dummy_hcd, libcomposite, usbip-host, vhci-hcd, uinput, and dotnet before taking the
    golden checkpoint 'etherbus-linux-clean'.
  - Runs scripts/hil-linux-loopback.sh and scripts/test-deb-client-upgrade.sh on SEPARATE clean
    checkpoint restores so mutually exclusive preconditions never contaminate each other.
#>
[CmdletBinding()]
param(
    [ValidateSet("Provision", "Test", "Status", "Teardown")]
    [string]$Action = "Status",
    [string]$VmName = "EtherBus-Linux-HIL",
    [string]$SwitchName = "Default Switch",
    [int]$CpuCount = 2,
    [int64]$MemoryGB = 2,
    [string]$DebPath = "",
    [string]$PreviousDebPath = "",
    [string]$LogDirectory = ""
)

$ErrorActionPreference = "Stop"
Import-Module (Join-Path $PSScriptRoot "VmHarnessCommon.psm1") -Force

$RepoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$LinuxWorkDir = Join-Path (Get-HarnessRoot) "linux"
$CheckpointName = "etherbus-linux-clean"
$GuestUser = "etherbus-ci"
# Pinned Alpine 3.21 digest used only when host qemu-img is absent to convert qcow2 -> dynamic vhdx.
$AlpineDigestImage = "alpine:3.21@sha256:a8560b36e8b8210634f77d9f7f9efd7ffa463e380b75e2e74aff4511df3ef88c"

function Get-SshPaths {
    return [PSCustomObject]@{
        PrivateKey = Join-Path $LinuxWorkDir "id_ed25519"
        PublicKey  = Join-Path $LinuxWorkDir "id_ed25519.pub"
        KnownHosts = Join-Path $LinuxWorkDir "known_hosts"
    }
}

function Invoke-GuestSsh {
    param(
        [Parameter(Mandatory)][string]$Ip,
        [Parameter(Mandatory)][string]$Command,
        [int]$TimeoutSeconds = 300,
        [switch]$AcceptNewHostKey
    )
    $keys = Get-SshPaths
    $hostKeyOpt = if ($AcceptNewHostKey) { "accept-new" } else { "yes" }
    $psi = [System.Diagnostics.ProcessStartInfo]::new("ssh")
    foreach ($arg in @(
        "-i", $keys.PrivateKey,
        "-o", "IdentitiesOnly=yes",
        "-o", "BatchMode=yes",
        "-o", "ConnectTimeout=10",
        "-o", "HostKeyAlias=etherbus-linux-hil",
        "-o", "UserKnownHostsFile=$($keys.KnownHosts)",
        "-o", "StrictHostKeyChecking=$hostKeyOpt",
        "$GuestUser@$Ip",
        $Command
    )) {
        $psi.ArgumentList.Add($arg)
    }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($psi)
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($TimeoutSeconds * 1000)) {
        try { $p.Kill($true) } catch {}
        throw "Guest SSH command timed out after ${TimeoutSeconds}s."
    }
    return [PSCustomObject]@{
        ExitCode = $p.ExitCode
        StdOut   = $outTask.Result.TrimEnd()
        StdErr   = $errTask.Result.TrimEnd()
    }
}

function Copy-ToGuest {
    param(
        [Parameter(Mandatory)][string]$Ip,
        [Parameter(Mandatory)][string]$LocalPath,
        [Parameter(Mandatory)][string]$RemotePath
    )
    $keys = Get-SshPaths
    & scp.exe -i $keys.PrivateKey -o IdentitiesOnly=yes -o BatchMode=yes -o HostKeyAlias=etherbus-linux-hil -o UserKnownHostsFile="$($keys.KnownHosts)" -o StrictHostKeyChecking=yes $LocalPath "${GuestUser}@${Ip}:${RemotePath}"
    if ($LASTEXITCODE -ne 0) { throw "scp failed copying '$LocalPath' -> '${Ip}:${RemotePath}'" }
}

function Wait-GuestSshReady {
    param([string]$Ip, [int]$TimeoutSeconds = 180, [switch]$AcceptNewHostKey)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $r = Invoke-GuestSsh -Ip $Ip -Command "echo READY" -TimeoutSeconds 15 -AcceptNewHostKey:$AcceptNewHostKey
            if ($r.ExitCode -eq 0 -and $r.StdOut.Trim() -eq "READY") { return }
        } catch {}
        Start-Sleep -Seconds 3
    }
    throw "Timed out after ${TimeoutSeconds}s waiting for SSH on $Ip."
}

function Convert-Qcow2ToVhdx {
    param([string]$Qcow2Path, [string]$VhdxPath)
    $localQemu = Get-Command qemu-img -ErrorAction SilentlyContinue
    if ($localQemu) {
        Write-Host "Converting qcow2 -> dynamic VHDX using host qemu-img..." -ForegroundColor Cyan
        & $localQemu.Source convert -f qcow2 -O vhdx -o subformat=dynamic $Qcow2Path $VhdxPath
        if ($LASTEXITCODE -ne 0) { throw "qemu-img convert failed." }
        return
    }
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        throw "Neither host qemu-img nor Docker is available to convert Debian qcow2 -> vhdx."
    }
    Write-Host "Converting qcow2 -> dynamic VHDX using ephemeral pinned Alpine container..." -ForegroundColor Cyan
    $dir = Split-Path $Qcow2Path -Parent
    $inName = Split-Path $Qcow2Path -Leaf
    $outName = Split-Path $VhdxPath -Leaf
    docker run --rm -v "${dir}:/work" $AlpineDigestImage sh -c "apk add --no-cache -q qemu-img && qemu-img convert -f qcow2 -O vhdx -o subformat=dynamic /work/$inName /work/$outName"
    if ($LASTEXITCODE -ne 0) { throw "Containerized qemu-img convert failed." }
}

function Build-LocalAmd64Deb([string]$OutputDir) {
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    Write-Host "Building fresh linux-x64 .deb from current worktree via Docker..." -ForegroundColor Cyan
    $dockerfile = Join-Path $RepoRoot "docker\Dockerfile.service"
    $stageDir = Join-Path $OutputDir "publish-amd64"
    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
    $env:DOCKER_BUILDKIT = "1"
    docker build -f $dockerfile --target publish-export --output "type=local,dest=$stageDir" $RepoRoot | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish linux-x64 binaries from Dockerfile.service." }
    $propsXml = [xml](Get-Content (Join-Path $RepoRoot "windows\Directory.Build.props"))
    $baseVer = ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ($baseVer -match '^(\d+)\.(\d+)\.(\d+)$') {
        $debVer = "$($Matches[1]).$($Matches[2]).$([int]$Matches[3] + 1)~vm.1"
    } else {
        $debVer = "99.0.0~vm.1"
    }
    $debOut = Join-Path $OutputDir "deb"
    Remove-Item $debOut -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $debOut | Out-Null
    docker run --rm -v "${RepoRoot}:/repo:ro" -v "${stageDir}:/pub:ro" -v "${debOut}:/out" `
        mcr.microsoft.com/dotnet/runtime:10.0@sha256:fd9f0ef6eebba5a6b277dc9bdc035f0e026b01cd76b7f31ebb589fae2ed552b6 `
        bash /repo/packaging/debian/build-deb.sh $debVer amd64 /pub /out | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Failed to build amd64 .deb package." }
    Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    $deb = Get-ChildItem $debOut -Filter "*.deb" | Select-Object -First 1
    if (-not $deb) { throw "No .deb produced in $debOut" }
    return $deb.FullName
}

function Invoke-Provision {
    Assert-ElevatedAdministrator
    New-Item -ItemType Directory -Force -Path $LinuxWorkDir | Out-Null
    $state = Get-VmHarnessState
    if ($state.linux -and (Get-HarnessVmById $state.linux.vmId)) {
        Write-Host "Harness Linux VM already exists (Id=$($state.linux.vmId)). Run '-Action Teardown' first to rebuild from scratch." -ForegroundColor Yellow
        return
    }
    if (Get-VM -Name $VmName -ErrorAction SilentlyContinue) {
        throw "A non-harness VM named '$VmName' already exists. Pass a different -VmName so existing VMs are never touched."
    }

    $baseUrl = "https://cloud.debian.org/images/cloud/trixie/latest"
    $qcow2Name = "debian-13-generic-amd64.qcow2"
    $qcow2Path = Join-Path $LinuxWorkDir $qcow2Name
    $sumsPath = Join-Path $LinuxWorkDir "SHA512SUMS"
    $vhdxPath = Join-Path $LinuxWorkDir "etherbus-linux-hil.vhdx"

    Write-Host "=== [1/5] Downloading & SHA-512 verifying official Debian 13 generic amd64 image ===" -ForegroundColor Cyan
    Invoke-WebRequest -Uri "$baseUrl/SHA512SUMS" -OutFile $sumsPath -UseBasicParsing
    $expectedLine = (Get-Content $sumsPath | Where-Object { $_ -match "\s+\*?$([regex]::Escape($qcow2Name))$" } | Select-Object -First 1)
    if (-not $expectedLine) { throw "Could not find $qcow2Name in Debian SHA512SUMS." }
    $expectedHash = ($expectedLine -split '\s+')[0].ToLowerInvariant()

    $needDownload = $true
    if (Test-Path $qcow2Path) {
        $existingHash = (Get-FileHash $qcow2Path -Algorithm SHA512).Hash.ToLowerInvariant()
        if ($existingHash -eq $expectedHash) {
            Write-Host "Cached $qcow2Name matches official SHA-512." -ForegroundColor Green
            $needDownload = $false
        }
    }
    if ($needDownload) {
        Invoke-WebRequest -Uri "$baseUrl/$qcow2Name" -OutFile $qcow2Path -UseBasicParsing
        $actualHash = (Get-FileHash $qcow2Path -Algorithm SHA512).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            Remove-Item $qcow2Path -Force -ErrorAction SilentlyContinue
            throw "SHA-512 mismatch on $qcow2Name! expected=$expectedHash actual=$actualHash"
        }
    }

    Write-Host "=== [2/5] Converting qcow2 -> 16GB dynamic VHDX ===" -ForegroundColor Cyan
    Remove-Item $vhdxPath -Force -ErrorAction SilentlyContinue
    Convert-Qcow2ToVhdx -Qcow2Path $qcow2Path -VhdxPath $vhdxPath
    Resize-VHD -Path $vhdxPath -SizeBytes 16GB

    Write-Host "=== [3/5] Generating dedicated SSH key & NoCloud cidata ISO ===" -ForegroundColor Cyan
    $keys = Get-SshPaths
    Remove-Item $keys.PrivateKey, $keys.PublicKey, $keys.KnownHosts -Force -ErrorAction SilentlyContinue
    $kgPsi = [System.Diagnostics.ProcessStartInfo]::new("ssh-keygen.exe", "-t ed25519 -N `"`" -C `"etherbus-vm-harness`" -f `"$($keys.PrivateKey)`"")
    $kgPsi.RedirectStandardOutput = $true; $kgPsi.RedirectStandardError = $true; $kgPsi.UseShellExecute = $false
    $kgProc = [System.Diagnostics.Process]::Start($kgPsi); $kgProc.WaitForExit()
    if ($kgProc.ExitCode -ne 0) { throw "ssh-keygen failed: $($kgProc.StandardError.ReadToEnd())" }
    Set-OwnerOnlyAcl $keys.PrivateKey
    $pubKey = (Get-Content $keys.PublicKey -Raw).Trim()

    $seedDir = Join-Path $LinuxWorkDir "cidata-src"
    Remove-Item $seedDir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $seedDir | Out-Null
    $instanceId = "etherbus-linux-$([Guid]::NewGuid().ToString('N').Substring(0,8))"
    Set-Content -Path (Join-Path $seedDir "meta-data") -Encoding ASCII -Value @"
instance-id: $instanceId
local-hostname: etherbus-linux-hil
"@
    Set-Content -Path (Join-Path $seedDir "user-data") -Encoding ASCII -Value @"
#cloud-config
users:
  - name: $GuestUser
    groups: [sudo]
    shell: /bin/bash
    sudo: ALL=(ALL) NOPASSWD:ALL
    ssh_authorized_keys:
      - $pubKey
  - name: etherbus-user
    shell: /bin/sh
package_update: true
packages:
  - ca-certificates
  - curl
  - hyperv-daemons
  - iptables
  - usbutils
  - usbip
  - udev
runcmd:
  - curl -fsSL https://packages.microsoft.com/config/debian/13/packages-microsoft-prod.deb -o /tmp/ms-prod.deb || curl -fsSL https://packages.microsoft.com/config/debian/12/packages-microsoft-prod.deb -o /tmp/ms-prod.deb
  - dpkg -i /tmp/ms-prod.deb && rm -f /tmp/ms-prod.deb
  - apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq dotnet-runtime-10.0
  - modprobe -a dummy_hcd libcomposite usbip-host vhci-hcd uinput
"@
    $seedIso = Join-Path $LinuxWorkDir "cidata.iso"
    New-IsoFromDirectory -SourceDirectory $seedDir -IsoPath $seedIso -VolumeLabel "cidata"
    Remove-Item $seedDir -Recurse -Force

    Write-Host "=== [4/5] Creating Hyper-V Gen 2 VM ($VmName) & running cloud-init ===" -ForegroundColor Cyan
    $vm = New-VM -Name $VmName -Generation 2 -MemoryStartupBytes ($MemoryGB * 1GB) -VHDPath $vhdxPath -SwitchName $SwitchName
    $state.linux = [PSCustomObject]@{
        vmId           = $vm.Id.ToString()
        vmName         = $vm.Name
        vhdxPath       = $vhdxPath
        checkpointName = $CheckpointName
        provisionedUtc = $null
    }
    Save-VmHarnessState $state

    try {
        Set-VMProcessor -VM $vm -Count $CpuCount
        Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate "MicrosoftUEFICertificateAuthority"
        Set-VM -VM $vm -AutomaticCheckpointsEnabled $false
        Add-VMDvdDrive -VM $vm -Path $seedIso | Out-Null

        Start-VM -VM $vm
        $ip = Wait-VmIpv4Address -VmId $vm.Id -TimeoutSeconds 180
        Write-Host "Guest obtained IPv4: $ip; waiting for SSH & cloud-init completion..." -ForegroundColor Cyan
        Wait-GuestSshReady -Ip $ip -TimeoutSeconds 180 -AcceptNewHostKey

        $ci = Invoke-GuestSsh -Ip $ip -Command "cloud-init status --wait" -TimeoutSeconds 600
        if ($ci.ExitCode -ne 0) { throw "cloud-init failed ($($ci.ExitCode)): $($ci.StdOut) $($ci.StdErr)" }

        Write-Host "=== [5/5] Verifying required kernel modules & .NET 10 before golden checkpoint ===" -ForegroundColor Cyan
        $verify = Invoke-GuestSsh -Ip $ip -Command 'set -e; export PATH="$PATH:/usr/sbin:/sbin"; for m in dummy_hcd libcomposite usbip-host vhci-hcd uinput; do sudo /usr/sbin/modinfo "$m" >/dev/null; done; command -v usbip >/dev/null; command -v iptables >/dev/null; dotnet --list-runtimes | grep -q "Microsoft.NETCore.App 10\."; echo VERIFIED' -TimeoutSeconds 60
        if ($verify.ExitCode -ne 0 -or $verify.StdOut.Trim() -ne "VERIFIED") {
            throw "Linux VM prerequisite verification failed: $($verify.StdOut) $($verify.StdErr)"
        }

        Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 60
        Get-VMDvdDrive -VM $vm | Remove-VMDvdDrive
        Checkpoint-VM -VM $vm -SnapshotName $CheckpointName
        $state.linux.provisionedUtc = (Get-Date).ToUniversalTime().ToString("o")
        Save-VmHarnessState $state
        Write-Host "Golden checkpoint '$CheckpointName' created for VM '$($vm.Name)' (Id=$($vm.Id))." -ForegroundColor Green
    } catch {
        Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 30
        Remove-VM -VM $vm -Force -ErrorAction SilentlyContinue
        $state.linux = $null
        Save-VmHarnessState $state
        throw
    } finally {
        Remove-Item $seedIso -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-Test {
    Assert-ElevatedAdministrator
    $state = Get-VmHarnessState
    if (-not $state.linux) { throw "No provisioned Linux harness VM found. Run '-Action Provision' first." }
    $vm = Get-HarnessVmById $state.linux.vmId
    if (-not $vm) { throw "Recorded Linux harness VM ($($state.linux.vmId)) no longer exists." }

    $outLogs = if ([string]::IsNullOrWhiteSpace($LogDirectory)) {
        Join-Path (Get-HarnessRoot) ("logs\linux-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
    } else { $LogDirectory }
    New-Item -ItemType Directory -Force -Path $outLogs | Out-Null

    $resolvedDeb = $DebPath
    if ([string]::IsNullOrWhiteSpace($resolvedDeb)) {
        $resolvedDeb = Build-LocalAmd64Deb -OutputDir (Join-Path $LinuxWorkDir "built-deb")
    }
    if (-not (Test-Path $resolvedDeb)) { throw "Deb package not found at '$resolvedDeb'." }

    # --- Suite 1: Virtual-USB dummy_hcd + vhci-hcd kernel loopback HIL ---
    Write-Host "`n=== [Suite 1] Restoring '$CheckpointName' for hil-linux-loopback.sh ===" -ForegroundColor Cyan
    Restore-HarnessCheckpoint -VmId $vm.Id -CheckpointName $CheckpointName
    Start-VM -VM $vm
    try {
        $ip = Wait-VmIpv4Address -VmId $vm.Id -TimeoutSeconds 120
        Wait-GuestSshReady -Ip $ip -TimeoutSeconds 120
        Copy-ToGuest -Ip $ip -LocalPath $resolvedDeb -RemotePath "/tmp/etherbus-new.deb"
        Copy-ToGuest -Ip $ip -LocalPath (Join-Path $RepoRoot "scripts\hil-linux-loopback.sh") -RemotePath "/tmp/hil-linux-loopback.sh"

        $setupScriptLocal = Join-Path $outLogs "run-loopback-setup.sh"
        $setupBody = @"
#!/usr/bin/env bash
set -euo pipefail
dpkg -i /tmp/etherbus-new.deb || apt-get install -f -y
usermod -aG etherbus etherbus-user
install -d -m 0700 /etc/etherbus
cat <<EOF > /etc/etherbus/hub.json
{
  "schemaVersion": 1,
  "role": "both",
  "bindAddresses": ["$ip"],
  "tcpKeepAliveIdleSeconds": 5,
  "tcpKeepAliveIntervalSeconds": 2,
  "tcpKeepAliveRetryCount": 2,
  "reclaimTimeoutSeconds": 10,
  "maxBoundDevices": 16,
  "allowlistRules": [
    { "id": "hil-acm", "hardwareId": "1d6b:0104", "allowMassStorage": false, "label": "HIL-CDC-ACM" }
  ]
}
EOF
chmod 0600 /etc/etherbus/hub.json
modprobe -a usbip-host vhci-hcd dummy_hcd libcomposite
systemctl restart etherbus.service
sleep 2
sed -i 's/\r$//' /tmp/hil-linux-loopback.sh
chmod +x /tmp/hil-linux-loopback.sh
/tmp/hil-linux-loopback.sh
"@
        [System.IO.File]::WriteAllText($setupScriptLocal, ($setupBody -replace "`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))
        Copy-ToGuest -Ip $ip -LocalPath $setupScriptLocal -RemotePath "/tmp/run-loopback-setup.sh"
        $res = Invoke-GuestSsh -Ip $ip -Command "sudo bash /tmp/run-loopback-setup.sh" -TimeoutSeconds 300
        Set-Content -Path (Join-Path $outLogs "suite1-loopback.log") -Value ($res.StdOut + "`n" + $res.StdErr) -Encoding UTF8
        $journal = Invoke-GuestSsh -Ip $ip -Command "sudo journalctl -u etherbus.service -n 120 --no-pager" -TimeoutSeconds 30
        Set-Content -Path (Join-Path $outLogs "suite1-journal.log") -Value $journal.StdOut -Encoding UTF8
        if ($res.ExitCode -ne 0) {
            throw "Suite 1 (hil-linux-loopback.sh) FAILED (exit=$($res.ExitCode)). See $outLogs\suite1-loopback.log"
        }
        Write-Host "PASS: Suite 1 (hil-linux-loopback.sh) passed! Logs: $outLogs" -ForegroundColor Green
    } finally {
        Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 45
    }

    # --- Suite 2: Client-only .deb upgrade preservation (separate clean checkpoint restore!) ---
    if (-not [string]::IsNullOrWhiteSpace($PreviousDebPath)) {
        if (-not (Test-Path $PreviousDebPath)) { throw "Previous .deb not found at '$PreviousDebPath'." }
        Write-Host "`n=== [Suite 2] Restoring '$CheckpointName' for test-deb-client-upgrade.sh ===" -ForegroundColor Cyan
        Restore-HarnessCheckpoint -VmId $vm.Id -CheckpointName $CheckpointName
        Start-VM -VM $vm
        try {
            $ip = Wait-VmIpv4Address -VmId $vm.Id -TimeoutSeconds 120
            Wait-GuestSshReady -Ip $ip -TimeoutSeconds 120
            Copy-ToGuest -Ip $ip -LocalPath $PreviousDebPath -RemotePath "/tmp/etherbus-old.deb"
            Copy-ToGuest -Ip $ip -LocalPath $resolvedDeb -RemotePath "/tmp/etherbus-new.deb"
            Copy-ToGuest -Ip $ip -LocalPath (Join-Path $RepoRoot "scripts\test-deb-client-upgrade.sh") -RemotePath "/tmp/test-deb-client-upgrade.sh"

            $res2 = Invoke-GuestSsh -Ip $ip -Command "sudo sed -i 's/\r$//' /tmp/test-deb-client-upgrade.sh && sudo chmod +x /tmp/test-deb-client-upgrade.sh && sudo /tmp/test-deb-client-upgrade.sh /tmp/etherbus-old.deb /tmp/etherbus-new.deb" -TimeoutSeconds 180
            Set-Content -Path (Join-Path $outLogs "suite2-upgrade.log") -Value ($res2.StdOut + "`n" + $res2.StdErr) -Encoding UTF8
            if ($res2.ExitCode -ne 0) {
                throw "Suite 2 (test-deb-client-upgrade.sh) FAILED (exit=$($res2.ExitCode)). See $outLogs\suite2-upgrade.log"
            }
            Write-Host "PASS: Suite 2 (test-deb-client-upgrade.sh) passed! Logs: $outLogs" -ForegroundColor Green
        } finally {
            Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 45
        }
    } else {
        Write-Host "INFO: Skipping Suite 2 (pass -PreviousDebPath <old.deb> to run client-only .deb upgrade verification)." -ForegroundColor DarkGray
    }
}

function Invoke-Status {
    $state = Get-VmHarnessState
    if (-not $state.linux) {
        Write-Host "Linux VM Harness: NOT PROVISIONED" -ForegroundColor Yellow
        return
    }
    Write-Host "Linux VM Harness State:" -ForegroundColor Cyan
    $state.linux | Format-List
}

function Invoke-Teardown {
    Assert-ElevatedAdministrator
    $state = Get-VmHarnessState
    if ($state.linux) {
        $vm = Get-HarnessVmById $state.linux.vmId
        if ($vm) {
            Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 30
            Remove-VM -VM $vm -Force
            Write-Host "Removed Hyper-V VM '$($vm.Name)' (Id=$($vm.Id))." -ForegroundColor Green
        }
        $state.linux = $null
        Save-VmHarnessState $state
    }
    if (Test-Path $LinuxWorkDir) {
        Remove-Item $LinuxWorkDir -Recurse -Force
    }
    Write-Host "Linux VM Harness teardown complete." -ForegroundColor Green
}

switch ($Action) {
    "Provision" { Invoke-Provision }
    "Test"      { Invoke-Test }
    "Status"    { Invoke-Status }
    "Teardown"  { Invoke-Teardown }
}
