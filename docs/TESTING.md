# EtherBus Deterministic Testing & Automation Guide

This document covers the three reproducible verification layers beyond unit tests:

1. **Self-cleaning Linux Docker CI & IPC smoke tests** (`dev.ps1 linux-docker-test`)
2. **Automated Hyper-V Linux & Windows 11 VM harnesses** (`scripts/vm/`)
3. **Scripted Raspberry Pi 4B Hardware-in-the-Loop (HIL) suite** (`scripts/hil-pi-suite.ps1`)

---

## 1. Deterministic, Self-Cleaning Linux Docker Workflow

Run the full Linux `.NET 10` test suite, Debian `.deb` packaging checks (`shellcheck`, `build-deb.sh`, `lintian`, `systemd-analyze verify`), and live Unix Domain Socket `SO_PEERCRED` smoke test without leaving orphaned images behind:

```powershell
.\dev.ps1 linux-docker-test
```

### How it avoids orphaned image bloat
- **Zero exported test images:** The `tests` and `package-checks` stages build with BuildKit `--output type=cacheonly`, executing all checks without exporting multi-gigabyte untagged images into `docker images`.
- **Fresh execution on cached dependencies:** Both stages take `--build-arg ETHERBUS_TEST_RUN_ID=<runId>` strictly after dependency restore / `apt-get` layers, so NuGet and Debian tool layers stay cached while tests and packaging checks execute fresh on every invocation.
- **Run-scoped ephemeral smoke tags:** The `runtime` smoke image is tagged `etherbus-service:smoke-<runId>` with `com.etherbus.ephemeral=true` and removed automatically in `finally` (pass `-KeepImage` to inspect it).
- **Scoped cleanup:** Run `.\dev.ps1 linux-docker-clean` to remove only ephemeral test containers and images (`com.etherbus.ephemeral=true` plus legacy `etherbus-service:dev`/`smoke-*` tags, leaving production containers and unrelated images such as `grafana/otel-lgtm` untouched). Pass `-PruneBuildCache` only when you explicitly want to trim shared BuildKit cache (`>24h`, keeping up to `4GB`).

---

## 2. Hyper-V VM Automation (Linux & Windows 11)

All VM harness state, SSH keys, DPAPI credentials, and virtual disks live under `.vm-harness/` (gitignored). Harness-owned VMs are tracked strictly by immutable Hyper-V `VMId` (GUID) in `.vm-harness/state.json`, so pre-existing user VMs are never modified.

Both harnesses build their seed ISOs natively using Windows's built-in `IMAPI2FS.MsftFileSystemImage` COM API (no third-party `mkisofs` or `oscdimg` required). Run VM commands from an **elevated Administrator PowerShell** session.

### 2a. Linux Debian 13 (`generic`) Hyper-V VM

Runs `scripts/hil-linux-loopback.sh` (virtual CDC-ACM USB gadget via `dummy_hcd` + `libcomposite` -> `usbip-host` -> `vhci-hcd`, `/vhci_hcd.` anti-recursion, `SIGKILL` orphan recovery, `iptables DROP` keepalive recovery, and denied Mass Storage swap protection) and `scripts/test-deb-client-upgrade.sh` on **separate clean checkpoint restores**.

Key Debian/Hyper-V invariants enforced automatically by `scripts/vm/Invoke-LinuxVmHarness.ps1`:
- Downloads official **`debian-13-generic-amd64.qcow2`** (not `genericcloud`, which omits `dummy_hcd`, `libcomposite`, `usbip-host`, and `vhci-hcd`) and verifies its official **SHA-512** checksum against `cloud.debian.org`.
- Configures Hyper-V Generation 2 Secure Boot with `MicrosoftUEFICertificateAuthority`.
- Provisions via a `cidata` NoCloud ISO (dedicated Ed25519 SSH key, non-root `etherbus-user`, `usbip`, `iptables`, and `.NET 10` runtime), verifies all five kernel modules before taking golden checkpoint **`etherbus-linux-clean`**.

```powershell
# One-time unattended provision + golden checkpoint
.\scripts\vm\Invoke-LinuxVmHarness.ps1 -Action Provision

# Build fresh amd64 .deb from current worktree and run virtual-USB loopback HIL
.\scripts\vm\Invoke-LinuxVmHarness.ps1 -Action Test

# Also run isolated client-only .deb upgrade preservation against a baseline .deb
.\scripts\vm\Invoke-LinuxVmHarness.ps1 -Action Test -PreviousDebPath .\etherbus-service_2.3.2-1_amd64.deb

# Inspect or remove harness VM and disks
.\scripts\vm\Invoke-LinuxVmHarness.ps1 -Action Status
.\scripts\vm\Invoke-LinuxVmHarness.ps1 -Action Teardown
```

### 2b. Windows 11 (Gen 2 + vTPM) Clean-Machine MSI VM

Verifies fresh MSI install, optional upgrade from a previous MSI, post-reboot `usbip2_ude` + `usbip2_filter` `RUNNING` state, `EtherBusService` health, and Named Pipe `GetDriverStatus` over **Hyper-V PowerShell Direct** (VMBus, zero WinRM/firewall setup).

Key Windows 11/Hyper-V invariants enforced automatically by `scripts/vm/Invoke-WindowsVmHarness.ps1`:
- Enables Generation 2 UEFI, Secure Boot (`MicrosoftWindows`), and **vTPM** (`Enable-VMTPM`).
- Generates an ephemeral 24-character local Administrator password stored persistently with CurrentUser DPAPI (`.vm-harness/windows/admin.dpapi`), injects it transiently into an owner-only ACL `Autounattend.xml` ISO on a second SCSI DVD drive during initial setup (Gen 2 has no floppy controller), and deletes both the seed ISO (in `finally`) and `C:\Windows\Panther\Unattend.xml` before taking golden checkpoint **`etherbus-win11-clean`**.

```powershell
# One-time unattended provision from your Windows 11 ISO (e.g., Windows 11 IoT Enterprise LTSC 2024)
.\scripts\vm\Invoke-WindowsVmHarness.ps1 -Action Provision -WindowsIsoPath "D:\ISOs\windows_11_ltsc_2024_x64.iso"

# Restore golden checkpoint, install dist\EtherBus-v*-win-x64-Setup.exe (VC++ 14.40+ + MSI), reboot, verify drivers + service, and uninstall
.\scripts\vm\Invoke-WindowsVmHarness.ps1 -Action Test -TestUninstall

# Test upgrade from a prior official bundle/MSI to the current build
.\scripts\vm\Invoke-WindowsVmHarness.ps1 -Action Test -PreviousMsiPath .\EtherBus-v2.3.2-win-x64-Setup.exe -BundlePath .\dist\EtherBus-v2.3.3-win-x64-Setup.exe
```

---

## 3. Deterministic Raspberry Pi 4B Hardware-in-the-Loop (HIL) Suite

Stock Raspberry Pi OS kernels (`rpt-rpi-v8`) ship `usbip-host`, `vhci-hcd`, `libcomposite`, and `uinput`, while omitting `dummy_hcd`. Physical USB peripherals plugged into the Pi 4B's four VL805 xHCI ports provide true end-to-end hardware validation.

### Recommended 4-Port Desk Fixture Layout
All physical fixtures are optional; Tier 0 always runs with zero USB hardware connected, and Tier 1 executes every fixture explicitly opted into your local profile:

| Pi 4B Port | USB Speed / Class | Recommended Fixture | What It Proves |
| --- | --- | --- | --- |
| USB 3.0 (blue) | SuperSpeed / Multi-config Net | ASIX AX88179B USB-to-GbE (`0b95:1790`) | Multi-config `SET_CONFIGURATION` (`bCfg 2 -> 1`) via `usbip2_filter`, DHCP, source-bound ping + NIC counters, detach/re-attach |
| USB 2.0 (black) | High-Speed / Mass Storage `0x08` | Dedicated scratch USB flash drive | `allowMassStorage: true`, `CLEAR_HALT` stall recovery, Win32 `FSCTL_LOCK_VOLUME` + `FSCTL_DISMOUNT_VOLUME` safe eject, **cache-cold cross-remount SHA-256** verification |
| USB 2.0 (black) | Full-Speed / Serial OOB | FTDI FT232R USB-UART (`0403:6001`) | Deterministic `COMx` enumeration; add a 1-wire **TX <-> RX jumper** and set `"serialLoopback": true` for automated serial echo proof |
| USB 2.0 (black) | Full-Speed / HID | Wired gamepad or USB mouse | Interrupt endpoint enumeration and clean teardown |

### Setup & Execution
1. Copy `scripts/hil-profile.example.json` to `.hil-profile.local.json` (gitignored) and populate your Pi's IP, SSH user/key, DPAPI sudo secret path, and explicitly opted-in test fixtures.
   - Never commit `.hil-profile.local.json`; keep RFC 5737 documentation IPs (`192.0.2.x`) in committed examples.
   - Mass Storage write verification requires explicit `"allowDestructiveWriteTest": true` and a dedicated scratch volume (optionally pinned with `"expectedVolumeLabel"`).
2. Run the suite:

```powershell
# Run Tier 0 + all plugged-in fixtures declared in .hil-profile.local.json
.\dev.ps1 hil-pi

# Or invoke directly with extra flags
.\scripts\hil-pi-suite.ps1 -RequireAllFixtures -ReportPath .\artifacts\hil-report.json
.\scripts\hil-pi-suite.ps1 -Tier0Only
```

### What `hil-pi-suite.ps1` asserts
- **Tier 0:** SSH + `etherbus-cli --version` + `hostActive`, journald cursor + `boot_id` baseline, `/var/lib/etherbus` (`0700`) and secret (`0600`) ACLs, `SO_PEERCRED` (`etherbus` group read allowed, root-only `pair` denied, `nobody` denied), Windows `EtherBus.Service` + `usbip2_filter` active state, live certificate-pinned TLS `3246` `QueryRemoteMetrics`, and `/dev/uinput`.
- **Tier 1:** Explicit per-fixture attach/verify/clean-detach/re-attach cycles, refusing to disturb active sessions unless `-ForceDetachExisting` is supplied.
- **Post-run kernel gate:** Scans Pi `journalctl -k --after-cursor=<startCursor>` and fails on unexpected `invalid epnum`, soft lockup (`blocked for more than`), `BUG:`, `Oops:`, or `Call Trace` lines, or an unexpected reboot (`boot_id` change).
