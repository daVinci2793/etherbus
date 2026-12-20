<#
.SYNOPSIS
Deterministic Hyper-V Windows 11 (Gen 2 + vTPM + Secure Boot) VM automation for clean-machine
EtherBus MSI install, upgrade, reboot, and usbip2_ude + usbip2_filter verification via PowerShell Direct.

.DESCRIPTION
Codifies clean-machine Windows installer verification:
  - Uses a user-supplied Windows 11 ISO (-WindowsIsoPath, e.g. Windows 11 IoT Enterprise LTSC 2024).
  - Generates an ephemeral random local Administrator password protected with CurrentUser DPAPI.
  - Builds a native IMAPI2FS ISO containing Autounattend.xml attached as a second SCSI DVD drive
    (Gen 2 has no floppy controller), then deletes the answer-file ISO before taking the golden
    checkpoint 'etherbus-win11-clean'.
  - Runs MSI install/upgrade over Hyper-V PowerShell Direct (VMBus, zero WinRM/network setup),
    reboots the guest, and asserts usbip2_ude RUNNING, usbip2_filter RUNNING, EtherBusService
    Running, --health-check, and Named Pipe GetDriverStatus reporting usbip2_filter active.
#>
[CmdletBinding()]
param(
    [ValidateSet("Provision", "Test", "Status", "Teardown")]
    [string]$Action = "Status",
    [string]$VmName = "EtherBus-Win11-MSI",
    [string]$SwitchName = "Default Switch",
    [int]$CpuCount = 4,
    [int64]$MemoryGB = 4,
    [string]$WindowsIsoPath = "",
    [int]$ImageIndex = 1,
    [string]$BundlePath = "",
    [string]$MsiPath = "",
    [string]$PreviousMsiPath = "",
    [switch]$TestUninstall,
    [string]$LogDirectory = ""
)

$ErrorActionPreference = "Stop"
Import-Module (Join-Path $PSScriptRoot "VmHarnessCommon.psm1") -Force

$RepoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$WinWorkDir = Join-Path (Get-HarnessRoot) "windows"
$CheckpointName = "etherbus-win11-clean"
$SecretPath = Join-Path $WinWorkDir "admin.dpapi"

function Get-GuestCredential {
    $sec = Unprotect-HarnessSecret $SecretPath
    return [PSCredential]::new("Administrator", $sec)
}

function Wait-PowerShellDirect {
    param(
        [Parameter(Mandatory)][Guid]$VmId,
        [Parameter(Mandatory)][PSCredential]$Credential,
        [int]$TimeoutSeconds = 1200
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $ok = Invoke-Command -VMId $VmId -Credential $Credential -ErrorAction Stop -ScriptBlock {
                "PSD_READY"
            }
            if ($ok -eq "PSD_READY") { return }
        } catch {}
        Start-Sleep -Seconds 5
    }
    throw "Timed out after ${TimeoutSeconds}s waiting for PowerShell Direct on VM ($VmId)."
}

function New-RandomPassword([int]$Length = 24) {
    $chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#%^*_+"
    $bytes = New-Object byte[] $Length
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    $sb = [System.Text.StringBuilder]::new($Length)
    foreach ($b in $bytes) { [void]$sb.Append($chars[$b % $chars.Length]) }
    return $sb.ToString()
}

function Copy-FileToGuestWithRetry {
    param(
        [Parameter(Mandatory)][Guid]$VmId,
        [Parameter(Mandatory)][PSCredential]$Credential,
        [Parameter(Mandatory)][string]$LocalPath,
        [Parameter(Mandatory)][string]$RemotePath,
        [int]$MaxAttempts = 3
    )
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        $s = $null
        try {
            $s = New-PSSession -VMId $VmId -Credential $Credential -ErrorAction Stop
            Copy-Item -Path $LocalPath -Destination $RemotePath -ToSession $s -Force -ErrorAction Stop
            return
        } catch {
            if ($attempt -eq $MaxAttempts) { throw }
            Write-Warning "Copy-Item -ToSession attempt $attempt failed ($($_.Exception.Message)); retrying in 5s..."
            Start-Sleep -Seconds 5
        } finally {
            if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue }
        }
    }
}

function Invoke-Provision {
    Assert-ElevatedAdministrator
    if ([string]::IsNullOrWhiteSpace($WindowsIsoPath) -or -not (Test-Path $WindowsIsoPath)) {
        throw "Specify a valid -WindowsIsoPath (for example, a Windows 11 IoT Enterprise LTSC 2024 x64 ISO)."
    }
    New-Item -ItemType Directory -Force -Path $WinWorkDir | Out-Null

    $state = Get-VmHarnessState
    if ($state.windows -and (Get-HarnessVmById $state.windows.vmId)) {
        Write-Host "Harness Windows VM already exists (Id=$($state.windows.vmId)). Run '-Action Teardown' first to rebuild." -ForegroundColor Yellow
        return
    }
    if (Get-VM -Name $VmName -ErrorAction SilentlyContinue) {
        throw "A non-harness VM named '$VmName' already exists. Pass a different -VmName."
    }

    $vhdxPath = Join-Path $WinWorkDir "etherbus-win11.vhdx"
    $unattendDir = Join-Path $WinWorkDir "unattend-src"
    $unattendIso = Join-Path $WinWorkDir "autounattend.iso"
    Remove-Item $vhdxPath, $unattendDir, $unattendIso -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $unattendDir | Out-Null
    Set-OwnerOnlyAcl $unattendDir

    $plainPw = New-RandomPassword 24
    Protect-HarnessSecret -PlainText $plainPw -Path $SecretPath
    $xmlPw = [System.Security.SecurityElement]::Escape($plainPw)

    $vm = $null
    try {
        $autounattend = @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend">
  <settings pass="windowsPE">
    <component name="Microsoft-Windows-International-Core-WinPE" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
      <SetupUILanguage><UILanguage>en-US</UILanguage></SetupUILanguage>
      <InputLocale>en-US</InputLocale>
      <SystemLocale>en-US</SystemLocale>
      <UILanguage>en-US</UILanguage>
      <UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
      <DiskConfiguration>
        <Disk wcm:action="add">
          <DiskID>0</DiskID>
          <WillWipeDisk>true</WillWipeDisk>
          <CreatePartitions>
            <CreatePartition wcm:action="add"><Order>1</Order><Type>EFI</Type><Size>260</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>2</Order><Type>MSR</Type><Size>16</Size></CreatePartition>
            <CreatePartition wcm:action="add"><Order>3</Order><Type>Primary</Type><Extend>true</Extend></CreatePartition>
          </CreatePartitions>
          <ModifyPartitions>
            <ModifyPartition wcm:action="add"><Order>1</Order><PartitionID>1</PartitionID><Format>FAT32</Format><Label>System</Label></ModifyPartition>
            <ModifyPartition wcm:action="add"><Order>2</Order><PartitionID>3</PartitionID><Format>NTFS</Format><Label>Windows</Label><Letter>C</Letter></ModifyPartition>
          </ModifyPartitions>
        </Disk>
      </DiskConfiguration>
      <ImageInstall>
        <OSImage>
          <InstallFrom>
            <MetaData wcm:action="add"><Key>/IMAGE/INDEX</Key><Value>$ImageIndex</Value></MetaData>
          </InstallFrom>
          <InstallTo><DiskID>0</DiskID><PartitionID>3</PartitionID></InstallTo>
        </OSImage>
      </ImageInstall>
      <UserData>
        <AcceptEula>true</AcceptEula>
        <ProductKey><WillShowUI>Never</WillShowUI></ProductKey>
      </UserData>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
      <InputLocale>en-US</InputLocale>
      <SystemLocale>en-US</SystemLocale>
      <UILanguage>en-US</UILanguage>
      <UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <HideLocalAccountScreen>true</HideLocalAccountScreen>
        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
        <ProtectYourPC>3</ProtectYourPC>
      </OOBE>
      <UserAccounts>
        <AdministratorPassword>
          <Value>$xmlPw</Value>
          <PlainText>true</PlainText>
        </AdministratorPassword>
      </UserAccounts>
      <AutoLogon>
        <Enabled>true</Enabled>
        <LogonCount>1</LogonCount>
        <Username>Administrator</Username>
        <Password><Value>$xmlPw</Value><PlainText>true</PlainText></Password>
      </AutoLogon>
      <FirstLogonCommands>
        <SynchronousCommand wcm:action="add">
          <Order>1</Order>
          <CommandLine>powershell -NoProfile -Command "Set-ExecutionPolicy RemoteSigned -Force"</CommandLine>
          <Description>Allow local scripts for PowerShell Direct</Description>
        </SynchronousCommand>
      </FirstLogonCommands>
    </component>
  </settings>
</unattend>
"@
        $unattendXmlPath = Join-Path $unattendDir "Autounattend.xml"
        Set-Content -Path $unattendXmlPath -Value $autounattend -Encoding UTF8
        Set-OwnerOnlyAcl $unattendXmlPath
        New-IsoFromDirectory -SourceDirectory $unattendDir -IsoPath $unattendIso -VolumeLabel "AUTOUNATTEND"
        Set-OwnerOnlyAcl $unattendIso
        Remove-Item $unattendDir -Recurse -Force

        Write-Host "=== Creating Hyper-V Gen 2 + vTPM + Secure Boot Windows 11 VM ($VmName) ===" -ForegroundColor Cyan
        New-VHD -Path $vhdxPath -SizeBytes 40GB -Dynamic | Out-Null
        $vm = New-VM -Name $VmName -Generation 2 -MemoryStartupBytes ($MemoryGB * 1GB) -VHDPath $vhdxPath -SwitchName $SwitchName
        $state.windows = [PSCustomObject]@{
            vmId           = $vm.Id.ToString()
            vmName         = $vm.Name
            vhdxPath       = $vhdxPath
            checkpointName = $CheckpointName
            provisionedUtc = $null
        }
        Save-VmHarnessState $state

        Set-VMProcessor -VM $vm -Count $CpuCount
        Set-VM -VM $vm -AutomaticCheckpointsEnabled $false
        Set-VMKeyProtector -VM $vm -NewLocalKeyProtector
        Enable-VMTPM -VM $vm
        Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate "MicrosoftWindows"

        $winDvd = Add-VMDvdDrive -VM $vm -Path $WindowsIsoPath -Passthru
        Add-VMDvdDrive -VM $vm -Path $unattendIso | Out-Null
        Set-VMFirmware -VM $vm -FirstBootDevice $winDvd

        Start-VM -VM $vm
        Write-Host "Sending Gen 2 UEFI boot keystrokes (for 'Press any key to boot from CD or DVD')..." -ForegroundColor Cyan
        Send-VmBootKeyPress -VmId $vm.Id -DurationSeconds 10
        Write-Host "VM started. Waiting up to 25 minutes for unattended Windows 11 install & PowerShell Direct..." -ForegroundColor Cyan
        $cred = Get-GuestCredential
        Wait-PowerShellDirect -VmId $vm.Id -Credential $cred -TimeoutSeconds 1500

        # Clean any cached Panther unattend XML containing setup password before golden checkpoint.
        Invoke-Command -VMId $vm.Id -Credential $cred -ScriptBlock {
            Remove-Item "C:\Windows\Panther\Unattend.xml", "C:\Windows\Panther\Unattend\Unattend.xml" -Force -ErrorAction SilentlyContinue
        }

        Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 90
        Get-VMDvdDrive -VM $vm | Remove-VMDvdDrive
        Checkpoint-VM -VM $vm -SnapshotName $CheckpointName
        $state.windows.provisionedUtc = (Get-Date).ToUniversalTime().ToString("o")
        Save-VmHarnessState $state
        Write-Host "Golden checkpoint '$CheckpointName' created for VM '$($vm.Name)' (Id=$($vm.Id))." -ForegroundColor Green
    } catch {
        if ($vm) {
            Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 30
            Remove-VM -VM $vm -Force -ErrorAction SilentlyContinue
        }
        $state.windows = $null
        Save-VmHarnessState $state
        throw
    } finally {
        Remove-Item $unattendDir, $unattendIso -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-Test {
    Assert-ElevatedAdministrator
    $state = Get-VmHarnessState
    if (-not $state.windows) { throw "No provisioned Windows harness VM found. Run '-Action Provision -WindowsIsoPath <iso>' first." }
    $vm = Get-HarnessVmById $state.windows.vmId
    if (-not $vm) { throw "Recorded Windows harness VM ($($state.windows.vmId)) no longer exists." }

    $useBundle = $false
    $resolvedInstaller = $BundlePath
    if (-not [string]::IsNullOrWhiteSpace($resolvedInstaller)) {
        $useBundle = $true
    } elseif (-not [string]::IsNullOrWhiteSpace($MsiPath)) {
        $resolvedInstaller = $MsiPath
    } else {
        # Prefer the WiX Burn Setup bundle (*-Setup.exe) on clean Windows images since it installs VC++ 14.40+ + MSI.
        $foundBundle = Get-ChildItem (Join-Path $RepoRoot "dist") -Filter "EtherBus-v*-win-x64-Setup.exe" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($foundBundle) {
            $resolvedInstaller = $foundBundle.FullName
            $useBundle = $true
        } else {
            $foundMsi = Get-ChildItem (Join-Path $RepoRoot "dist") -Filter "EtherBus-v*-win-x64.msi" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if (-not $foundMsi) { throw "No Setup.exe or MSI found under dist\. Run '.\dev.ps1 win-bundle' (or 'win-msi') or pass -BundlePath / -MsiPath." }
            $resolvedInstaller = $foundMsi.FullName
        }
    }
    if (-not (Test-Path $resolvedInstaller)) { throw "Installer not found at '$resolvedInstaller'." }

    $outLogs = if ([string]::IsNullOrWhiteSpace($LogDirectory)) {
        Join-Path (Get-HarnessRoot) ("logs\win11-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
    } else { $LogDirectory }
    New-Item -ItemType Directory -Force -Path $outLogs | Out-Null

    Write-Host "=== Restoring '$CheckpointName' for clean-machine installer test ===" -ForegroundColor Cyan
    Restore-HarnessCheckpoint -VmId $vm.Id -CheckpointName $CheckpointName
    Start-VM -VM $vm
    $cred = Get-GuestCredential

    try {
        Wait-PowerShellDirect -VmId $vm.Id -Credential $cred -TimeoutSeconds 300
        # A freshly restored checkpoint can drop PowerShell Direct or lack the PnP service for the first minute.
        $settleDeadline = (Get-Date).AddSeconds(240)
        while ((Get-Date) -lt $settleDeadline) {
            try {
                $settled = Invoke-Command -VMId $vm.Id -Credential $cred -ErrorAction Stop -ScriptBlock {
                    $age = ((Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime).TotalSeconds
                    $age -ge 60 -and (Get-Service PlugPlay).Status -eq 'Running'
                }
                if ($settled) { break }
            } catch {}
            Start-Sleep -Seconds 5
        }
        Start-Sleep -Seconds 5
        $preBoot = Invoke-Command -VMId $vm.Id -Credential $cred -ScriptBlock {
            (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString("o")
        }

        if (-not [string]::IsNullOrWhiteSpace($PreviousMsiPath)) {
            if (-not (Test-Path $PreviousMsiPath)) { throw "Previous installer not found at '$PreviousMsiPath'." }
            Write-Host "Installing previous baseline installer for upgrade test..." -ForegroundColor Cyan
            $prevIsExe = $PreviousMsiPath.EndsWith(".exe", [StringComparison]::OrdinalIgnoreCase)
            $prevDest = if ($prevIsExe) { "C:\Windows\Temp\etherbus-prev-setup.exe" } else { "C:\Windows\Temp\etherbus-prev.msi" }
            Copy-FileToGuestWithRetry -VmId $vm.Id -Credential $cred -LocalPath $PreviousMsiPath -RemotePath $prevDest
            $prevCode = Invoke-Command -VMId $vm.Id -Credential $cred -ArgumentList $prevDest, $prevIsExe -ScriptBlock {
                param($dest, $isExe)
                if ($isExe) {
                    $p = Start-Process $dest -ArgumentList '/install /quiet /norestart /log "C:\Windows\Temp\etherbus-prev.log"' -Wait -PassThru
                } else {
                    $p = Start-Process msiexec.exe -ArgumentList "/i `"$dest`" /qn /norestart /L*v `"C:\Windows\Temp\etherbus-prev.log`"" -Wait -PassThru
                }
                return $p.ExitCode
            }
            if ($prevCode -notin @(0, 3010)) {
                try {
                    $ls = New-PSSession -VMId $vm.Id -Credential $cred -ErrorAction Stop
                    try { Copy-Item -Path "C:\Windows\Temp\etherbus-prev*.log" -Destination $outLogs -FromSession $ls -Force -ErrorAction SilentlyContinue }
                    finally { Remove-PSSession $ls -ErrorAction SilentlyContinue }
                } catch {}
                throw "Baseline install failed with exit code $prevCode. Logs: $outLogs"
            }
        }

        $targetDest = if ($useBundle) { "C:\Windows\Temp\etherbus-target-setup.exe" } else { "C:\Windows\Temp\etherbus-target.msi" }
        Write-Host "Copying and installing target $(if ($useBundle) { 'Burn Setup bundle' } else { 'MSI' }) ($resolvedInstaller)..." -ForegroundColor Cyan
        Copy-FileToGuestWithRetry -VmId $vm.Id -Credential $cred -LocalPath $resolvedInstaller -RemotePath $targetDest
        $exitCode = Invoke-Command -VMId $vm.Id -Credential $cred -ArgumentList $targetDest, $useBundle -ScriptBlock {
            param($dest, $isBundle)
            if ($isBundle) {
                $p = Start-Process $dest -ArgumentList '/install /quiet /norestart /log "C:\Windows\Temp\etherbus-target.log"' -Wait -PassThru
            } else {
                $p = Start-Process msiexec.exe -ArgumentList "/i `"$dest`" /qn /norestart /L*v `"C:\Windows\Temp\etherbus-target.log`"" -Wait -PassThru
            }
            return $p.ExitCode
        }
        Write-Host "Target installer exit code: $exitCode (0=ok, 3010=reboot required for driver)" -ForegroundColor Cyan
        if ($exitCode -notin @(0, 3010)) {
            try {
                $ls = New-PSSession -VMId $vm.Id -Credential $cred -ErrorAction Stop
                try { Copy-Item -Path "C:\Windows\Temp\etherbus-target*.log" -Destination $outLogs -FromSession $ls -Force -ErrorAction SilentlyContinue }
                finally { Remove-PSSession $ls -ErrorAction SilentlyContinue }
            } catch {}
            throw "Target install failed with exit code $exitCode. Logs: $outLogs"
        }

        Write-Host "Gracefully rebooting guest (shutdown /r /t 2 /f) to flush hives & activate usbip2_filter.sys..." -ForegroundColor Cyan
        Wait-PowerShellDirect -VmId $vm.Id -Credential $cred -TimeoutSeconds 180
        $curBoot = Invoke-Command -VMId $vm.Id -Credential $cred -ScriptBlock {
            (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString("o")
        }
        if ($curBoot -eq $preBoot) {
            try {
                Invoke-Command -VMId $vm.Id -Credential $cred -ScriptBlock { shutdown.exe /r /t 2 /f | Out-Null } -ErrorAction SilentlyContinue
            } catch {}
            Start-Sleep -Seconds 15
        }
        $rebootDeadline = (Get-Date).AddSeconds(300)
        $rebooted = $false
        while ((Get-Date) -lt $rebootDeadline) {
            try {
                $postBoot = Invoke-Command -VMId $vm.Id -Credential $cred -ErrorAction Stop -ScriptBlock {
                    (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString("o")
                }
                if ($postBoot -and $postBoot -ne $preBoot) {
                    $rebooted = $true
                    break
                }
            } catch {}
            Start-Sleep -Seconds 5
        }
        if (-not $rebooted) { throw "Timed out waiting for guest to finish graceful reboot." }
        # Allow Automatic services a few seconds after SCM reaches PowerShell Direct readiness.
        Start-Sleep -Seconds 5

        try {
            $logSession = New-PSSession -VMId $vm.Id -Credential $cred -ErrorAction Stop
            try {
                Copy-Item -Path "C:\Windows\Temp\etherbus-target*.log" -Destination $outLogs -FromSession $logSession -Force -ErrorAction SilentlyContinue
            } finally {
                Remove-PSSession $logSession -ErrorAction SilentlyContinue
            }
        } catch {
            Write-Warning "Could not copy guest installer logs: $($_.Exception.Message)"
        }

        Write-Host "Verifying post-reboot drivers, service, CLI health, and Named Pipe GetDriverStatus..." -ForegroundColor Cyan
        $verify = Invoke-Command -VMId $vm.Id -Credential $cred -ScriptBlock {
            $ErrorActionPreference = "Stop"
            $exe = "$env:ProgramFiles\EtherBus\EtherBus.Service.exe"
            $ver = (& $exe --version) -join " | "

            # Wait up to 45s after cold boot for EtherBusService + Named Pipe listener to become ready.
            $svc = $null
            $hlth = $null
            for ($attempt = 1; $attempt -le 22; $attempt++) {
                $svc = Get-Service EtherBusService -ErrorAction Stop
                if ($svc.Status -ne "Running") {
                    try { Start-Service EtherBusService -ErrorAction SilentlyContinue } catch {}
                    Start-Sleep -Seconds 2
                    continue
                }
                $rawHealth = & $exe --health-check 2>&1
                if ($LASTEXITCODE -eq 0 -and $rawHealth) {
                    $hlth = ($rawHealth -join "`n") | ConvertFrom-Json
                    break
                }
                Start-Sleep -Seconds 2
            }
            if (-not $hlth) {
                throw "EtherBusService did not pass --health-check within 45s post-reboot (service status=$($svc.Status))."
            }

            $ude = (sc.exe query usbip2_ude) -join "`n"
            $flt = (sc.exe query usbip2_filter) -join "`n"

            $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'EtherBus.Control.v1', [System.IO.Pipes.PipeDirection]::InOut)
            try {
                $pipe.Connect(5000)
                $b = [System.Text.Encoding]::UTF8.GetBytes('{"Command":"GetDriverStatus"}')
                $pipe.Write([BitConverter]::GetBytes([int]$b.Length), 0, 4)
                $pipe.Write($b, 0, $b.Length); $pipe.Flush()
                $rl = New-Object byte[] 4
                $ho = 0
                while ($ho -lt 4) {
                    $n = $pipe.Read($rl, $ho, 4 - $ho)
                    if ($n -le 0) { throw "IPC EOF reading response header" }
                    $ho += $n
                }
                $sz = [BitConverter]::ToInt32($rl, 0)
                if ($sz -le 0 -or $sz -gt 1048576) { throw "Invalid IPC frame length: $sz" }
                $buf = New-Object byte[] $sz
                $o = 0
                while ($o -lt $sz) {
                    $n = $pipe.Read($buf, $o, $sz - $o)
                    if ($n -le 0) { throw "IPC EOF reading response body ($o/$sz)" }
                    $o += $n
                }
                $resp = ([System.Text.Encoding]::UTF8.GetString($buf) | ConvertFrom-Json)
                $drv = ($resp.payloadJson | ConvertFrom-Json)
            } finally { $pipe.Dispose() }

            return [PSCustomObject]@{
                UdeRunning     = ($ude -match "STATE\s*:\s*4\s+RUNNING")
                FilterRunning  = ($flt -match "STATE\s*:\s*4\s+RUNNING")
                ServiceStatus  = $svc.Status.ToString()
                Version        = $ver
                HealthIsWinSvc = [bool]$hlth.isWindowsService
                DriverIsReady  = [bool]$drv.isReady
                DriverSummary  = [string]$drv.summary
            }
        }
        $verify | Format-List
        if (-not $verify.UdeRunning -or -not $verify.FilterRunning -or $verify.ServiceStatus -ne "Running" -or -not $verify.HealthIsWinSvc -or -not $verify.DriverIsReady -or ($verify.DriverSummary -notmatch "usbip2_filter.*active")) {
            throw "Post-reboot Windows verification FAILED! See details above."
        }
        Write-Host "PASS: Clean-machine Windows 11 MSI install + reboot + usbip2_ude + usbip2_filter verified!" -ForegroundColor Green

        if ($TestUninstall) {
            Write-Host "Testing clean uninstall..." -ForegroundColor Cyan
            $unCode = Invoke-Command -VMId $vm.Id -Credential $cred -ArgumentList $useBundle -ScriptBlock {
                param($isBundle)
                if ($isBundle) {
                    $p = Start-Process "C:\Windows\Temp\etherbus-target-setup.exe" -ArgumentList '/uninstall /quiet /norestart /log "C:\Windows\Temp\etherbus-uninstall.log"' -Wait -PassThru
                } else {
                    $p = Start-Process msiexec.exe -ArgumentList '/x "C:\Windows\Temp\etherbus-target.msi" /qn /norestart' -Wait -PassThru
                }
                return $p.ExitCode
            }
            if ($unCode -notin @(0, 3010)) { throw "Clean uninstall failed with exit code $unCode." }
            Write-Host "PASS: Clean uninstall succeeded (exit=$unCode)." -ForegroundColor Green
        }
    } finally {
        Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 60
    }
}

function Invoke-Status {
    $state = Get-VmHarnessState
    if (-not $state.windows) {
        Write-Host "Windows VM Harness: NOT PROVISIONED" -ForegroundColor Yellow
        return
    }
    Write-Host "Windows VM Harness State:" -ForegroundColor Cyan
    $state.windows | Format-List
}

function Invoke-Teardown {
    Assert-ElevatedAdministrator
    $state = Get-VmHarnessState
    if ($state.windows) {
        $vm = Get-HarnessVmById $state.windows.vmId
        if ($vm) {
            Stop-HarnessVmCleanly -VmId $vm.Id -TimeoutSeconds 30
            Remove-VM -VM $vm -Force
            Write-Host "Removed Hyper-V VM '$($vm.Name)' (Id=$($vm.Id))." -ForegroundColor Green
        }
        $state.windows = $null
        Save-VmHarnessState $state
    }
    if (Test-Path $WinWorkDir) {
        Remove-Item $WinWorkDir -Recurse -Force
    }
    Write-Host "Windows VM Harness teardown complete." -ForegroundColor Green
}

switch ($Action) {
    "Provision" { Invoke-Provision }
    "Test"      { Invoke-Test }
    "Status"    { Invoke-Status }
    "Teardown"  { Invoke-Teardown }
}
