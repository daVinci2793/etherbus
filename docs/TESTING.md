# EtherBus Deterministic Testing & Automation Guide

Choose a test environment based on what you need to check:

1. Use Docker for Linux package checks and IPC permissions (`dev.ps1 linux-docker-test`).
2. Use the Hyper-V harnesses for fresh installs and upgrades on Linux and Windows 11 (`scripts/vm/`).
3. Use a Raspberry Pi 4B for service checks on `arm64` and tests with physical USB devices (`scripts/hil-pi-suite.ps1`).

---

## 1. Deterministic, Self-Cleaning Linux Docker Workflow

The Docker run covers the Linux `.NET 10` test suite, Debian `.deb` packaging checks (`shellcheck`, `build-deb.sh`, `lintian`, `systemd-analyze verify`), and a Unix domain socket test with `SO_PEERCRED`:

```powershell
.\dev.ps1 linux-docker-test
```

### Docker images and build cache

- The `tests` and `package-checks` stages build with BuildKit `--output type=cacheonly`. They run every check without exporting multi-gigabyte untagged images into `docker images`.
- Both stages take `--build-arg ETHERBUS_TEST_RUN_ID=<runId>` only after the dependency restore and `apt-get` layers. NuGet and Debian tool layers stay cached, and the tests and packaging checks run fresh on every invocation.
- The `runtime` smoke image is tagged `etherbus-service:smoke-<runId>` with `com.etherbus.ephemeral=true`. A `finally` block removes it automatically; pass `-KeepImage` to inspect it.
- `.\dev.ps1 linux-docker-clean` removes only ephemeral test containers and images: those labeled `com.etherbus.ephemeral=true`, plus the legacy `etherbus-service:dev` and `smoke-*` tags. Production containers and unrelated images such as `grafana/otel-lgtm` are left untouched.
- Pass `-PruneBuildCache` only when you explicitly want to trim the shared BuildKit cache. It prunes cache older than 24 hours (`>24h`) and keeps up to `4GB` of it.

---

## 2. Hyper-V VM Automation (Linux & Windows 11)

All VM harness state, SSH keys, DPAPI credentials, and virtual disks live under `.vm-harness/`, which git ignores. The harnesses track the VMs they own only by immutable Hyper-V `VMId` (GUID) in `.vm-harness/state.json`, so they never modify a VM that existed before.

Both harnesses build their seed ISOs with the `IMAPI2FS.MsftFileSystemImage` COM API that ships with Windows, so you don't need third-party `mkisofs` or `oscdimg`. Run VM commands from an **elevated Administrator PowerShell** session.

### 2a. Linux Debian 13 (`generic`) Hyper-V VM

This harness runs `scripts/hil-linux-loopback.sh` and `scripts/test-deb-client-upgrade.sh` on **separate clean checkpoint restores**. The loopback script builds a virtual CDC-ACM USB gadget with `dummy_hcd` + `libcomposite` and passes it through `usbip-host` -> `vhci-hcd`. It covers `/vhci_hcd.` anti-recursion, `SIGKILL` orphan recovery, and `iptables DROP` keepalive recovery. It also checks swap protection: a denied Mass Storage gadget that replaces the allowed CDC-ACM gadget at the same bus ID must stay local.

During provisioning, `scripts/vm/Invoke-LinuxVmHarness.ps1`:

- Downloads the official **`debian-13-generic-amd64.qcow2`** image and verifies its official **SHA-512** checksum against `cloud.debian.org`. The `genericcloud` image won't work because it omits these modules: `dummy_hcd`, `libcomposite`, `usbip-host`, and `vhci-hcd`.
- Configures Hyper-V Generation 2 Secure Boot with `MicrosoftUEFICertificateAuthority`.
- Provisions the VM from a `cidata` NoCloud ISO with a dedicated Ed25519 SSH key, a non-root `etherbus-user`, `usbip`, `iptables`, and the `.NET 10` runtime. It verifies all five kernel modules before taking the golden checkpoint **`etherbus-linux-clean`**.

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

This harness verifies a fresh MSI install and, optionally, an upgrade from a previous MSI. After the reboot it checks that `usbip2_ude` + `usbip2_filter` are in the `RUNNING` state, that `EtherBusService` is healthy, and that the named pipe answers `GetDriverStatus`. It reaches the guest over **Hyper-V PowerShell Direct** (VMBus), so no WinRM or firewall setup is needed.

During provisioning, `scripts/vm/Invoke-WindowsVmHarness.ps1`:

- Enables Generation 2 UEFI, Secure Boot (`MicrosoftWindows`), and **vTPM** (`Enable-VMTPM`).
- Generates an ephemeral 24-character local Administrator password and stores it persistently with CurrentUser DPAPI (`.vm-harness/windows/admin.dpapi`).
- During initial setup, injects the password transiently into an `Autounattend.xml` ISO with an owner-only ACL. The ISO goes on a second SCSI DVD drive because Gen 2 has no floppy controller.
- Deletes both the seed ISO (in `finally`) and `C:\Windows\Panther\Unattend.xml` before taking the golden checkpoint **`etherbus-win11-clean`**.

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

Stock Raspberry Pi OS kernels (`rpt-rpi-v8`) ship `usbip-host`, `vhci-hcd`, `libcomposite`, and `uinput`, but not `dummy_hcd`. For USB attach and detach tests, connect physical peripherals to the Pi 4B's four VL805 xHCI ports.

### Recommended 4-Port Desk Fixture Layout

Tier 0 always runs and needs no USB peripherals. Tier 1 tests only the fixtures you enable in your local profile:

| Pi 4B Port | USB Speed / Class | Recommended Fixture | What It Proves |
| --- | --- | --- | --- |
| USB 3.0 (blue) | SuperSpeed / Multi-config Net | ASIX AX88179B USB-to-GbE (`0b95:1790`) | Multi-config `SET_CONFIGURATION` (`bCfg 2 -> 1`) via `usbip2_filter`, DHCP, source-bound ping + NIC counters, detach/re-attach |
| USB 2.0 (black) | High-Speed / Mass Storage `0x08` | Dedicated scratch USB flash drive | `allowMassStorage: true`, `CLEAR_HALT` stall recovery, Win32 `FSCTL_LOCK_VOLUME` + `FSCTL_DISMOUNT_VOLUME` safe eject, **cache-cold cross-remount SHA-256** verification |
| USB 2.0 (black) | Full-Speed / Serial OOB | FTDI FT232R USB-UART (`0403:6001`) | Deterministic `COMx` enumeration. With a 1-wire **TX <-> RX jumper** and `"serialLoopback": true`, it also proves serial echo automatically |
| USB 2.0 (black) | Full-Speed / HID | Wired gamepad or USB mouse | Interrupt endpoint enumeration and clean teardown |

### Setup & Execution

1. Copy `scripts/hil-profile.example.json` to `.hil-profile.local.json`, which git ignores. Fill in your Pi's IP, SSH user and key, the DPAPI sudo secret path, and the test fixtures you explicitly opt into.
   - Never commit `.hil-profile.local.json`. Committed examples should use RFC 5737 documentation IPs (`192.0.2.x`).
   - Mass Storage write verification runs only with `"allowDestructiveWriteTest": true` set explicitly and a dedicated scratch volume, which you can pin with `"expectedVolumeLabel"`.
2. Run the suite:

```powershell
# Run Tier 0 + all plugged-in fixtures declared in .hil-profile.local.json
.\dev.ps1 hil-pi

# Or invoke directly with extra flags
.\scripts\hil-pi-suite.ps1 -RequireAllFixtures -ReportPath .\artifacts\hil-report.json
.\scripts\hil-pi-suite.ps1 -Tier0Only
```

### What `hil-pi-suite.ps1` asserts

- **Tier 0:** Checks SSH, `etherbus-cli --version`, and `hostActive`. It records a journald cursor and `boot_id` baseline for the post-run gate. It verifies the `/var/lib/etherbus` (`0700`) directory and secret file permissions (`hub-tls.pfx` required at `0600`, plus `gamepad.key`, `controllers.json`, and `hub-peers.json` at `0600` when present), along with `SO_PEERCRED` authorization (`etherbus` group read allowed, root-only `pair` denied, `nobody` denied). It also confirms that Windows `EtherBus.Service` and `usbip2_filter` are active. The remaining checks call `QueryRemoteMetrics` over live certificate-pinned TLS on `3246` and check `/dev/uinput`.
- **Tier 1:** Runs an explicit attach, verify, clean-detach, and re-attach cycle for each fixture. It leaves active sessions alone unless you pass `-ForceDetachExisting`.
- **Post-run kernel gate:** Scans the Pi's `journalctl -k --after-cursor=<startCursor>` output. The gate fails on unexpected `invalid epnum`, soft lockup (`blocked for more than`), `BUG:`, `Oops:`, or `Call Trace` lines, and on an unexpected reboot, which shows up as a `boot_id` change.
