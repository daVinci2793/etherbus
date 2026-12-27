# EtherBus Packaging & Distribution Guide

Use `Setup.exe` for a Windows desktop, the `.deb` for a Linux service, or the [signed APK](#3-android-tv--shield-apk-cometherbusandroid) for Android TV. The standalone Windows MSI is for managed deployments and offline installs. See the [audit register](AUDIT-REMEDIATION.md) for installation results on each platform.

## 1. Windows Installer (WiX v5 Burn `Setup.exe` + `.msi`, WinGet-Ready)

Two WiX projects produce the Windows installers:

- Standalone MSI: `packaging/windows/EtherBus.Installer.wixproj` + `Package.wxs` (`WixToolset.Sdk` 5.0.2 plus `WixToolset.Firewall.wixext`, `WixToolset.UI.wixext` and `WixToolset.Util.wixext`).
- Interactive Burn bootstrapper: `packaging/windows-bundle/EtherBus.Bundle.wixproj` + `Bundle.wxs` (`WixToolset.Bal.wixext`, `WixToolset.Util.wixext`, native x64).

Build them locally:

```powershell
.\dev.ps1 win-publish
.\dev.ps1 win-msi
.\dev.ps1 win-bundle
```

Pick the installer that fits the machine:

- **`EtherBus-vX.Y.Z-win-x64-Setup.exe` (recommended for desktop users)**: Checks for the `Microsoft Visual C++ 2015-2022 Redistributable (x64)` (`msvcp140_atomic_wait.dll >= 14.40.0.0`). If it's missing, Setup downloads Microsoft's official `VC_redist.x64.exe` (`14.51.36231.0`), verifies its SHA-512 hash and installs it as a central deployment that Windows Update services. Setup then installs the embedded `EtherBus.msi` under a single Add/Remove Programs entry. It supports quiet automation (`/install /quiet /norestart`, `/uninstall /quiet /norestart`) and passes `ETHERBUS_FIREWALL_REMOTE_ADDRESSES="..."` through to the MSI.
- **`EtherBus-vX.Y.Z-win-x64.msi` (WinGet, GPO, Intune, offline installs)**: Installs per machine (`Scope="perMachine"`) into `%ProgramFiles%\EtherBus`. A stable `UpgradeCode` (`{E7B4C910-6A22-4F58-B8D3-2F49E1C0A111}`) and `<MajorUpgrade>` give clean in-place upgrades and block downgrades. At launch, prerequisite checks require `.NET Framework 4.8+` for the installer's custom-action shim. They also require `Microsoft Visual C++ 2015-2022 Redistributable (x64)` `14.40+` (`msvcp140_atomic_wait.dll`), which `usbip-win2` needs for `usbip.exe` and `libusbip.dll`. Install the redistributable with `EtherBus-Setup.exe`, `winget install Microsoft.VCRedist.2015+.x64`, or `https://aka.ms/vs/17/release/vc_redist.x64.exe`.

Use the same installer for upgrades when possible. A newer `Setup.exe` can take over a standalone `.msi` installation. If you switch from `Setup.exe` to the standalone `.msi`, the old Burn entry stays in Add/Remove Programs until you uninstall it.

The MSI writes full Add/Remove Programs metadata (`Publisher`, `ARPURLINFOABOUT`, `ARPHELPLINK`, `ARPCOMMENTS`). It uses native `ServiceInstall` + `ServiceControl` to register the Session 0 `EtherBusService` (`LocalSystem`). The installed maintenance helper sets delayed automatic start and the recovery actions: restart after 5 seconds on the first and second failures, then stop retrying, with a one-day reset interval. Repair keeps a manual or disabled startup type.

On Private and Domain networks, the installer's firewall rules allow inbound UDP `3245` only to the service executable and only from `LocalSubnet` by default. For a routed peer, pass its address or subnet at install time, for example `ETHERBUS_FIREWALL_REMOTE_ADDRESSES="192.0.2.10,198.51.100.0/24"`. Upgrades preserve this setting.

WinGet requires unattended (silent) installation and removal:

```powershell
msiexec /i EtherBus-v2.0.0-win-x64.msi /qn /norestart
msiexec /x EtherBus-v2.0.0-win-x64.msi /qn /norestart
```

For a WinGet submission, generate manifests from the published MSI with the [release-specific procedure](../packaging/winget/README.md). Take installer hashes and product codes from that release's artifact.

### Windows lifecycle

The desktop app's installation button opens a locally downloaded MSI, then closes the portable engine and window it owns. Reopen EtherBus from the Start menu after setup. The PowerShell scripts wrap `msiexec`; neither one installs the service on its own:

```powershell
.\Install-EtherBus.ps1 -MsiPath .\EtherBus-v2.0.0-win-x64.msi
.\Uninstall-EtherBus.ps1
```

Both wrappers accept `-Quiet` and `-WhatIf`. `Install-EtherBus.ps1` also accepts `-ExpectedSha256` and `-AllowUnsigned`, checks Authenticode signatures when present, and keeps a read-only handle on the MSI from verification through execution.

Windows Installer requests elevation and uses Restart Manager to handle files in use. Exit code `3010` means installation succeeded but the machine needs a restart. With `/norestart` or the package's default reboot suppression, the administrator decides when to reboot.

Before acceptance testing on hardware, check that the installed or published UI starts and shuts down cleanly on a Windows desktop:

```powershell
.\windows\scripts\Test-DesktopLifecycle.ps1 -ExecutablePath 'C:\Program Files\EtherBus\EtherBus.UI.exe'
```

The script launches its own windows and closes them, some as soon as they respond and others after polling has started. Each process must exit with code zero within 15 seconds. Close any EtherBus windows and stop forwarding devices before you run it.

Only the installer's DTF custom-action shim targets .NET Framework 4.8, which Windows 11 includes. The product itself stays on self-contained .NET 10. SCM access goes through SDK-generated Win32 bindings. Driver maintenance runs under a five-minute outer watchdog and a kill-on-close Job Object, and the helper waits until it's assigned to the job before it creates child processes. If driver staging fails, the transaction fails with it. Setup only creates the root hub when it doesn't already exist.

A major upgrade removes the old product after `InstallExecute`, inside the transaction. For reference counting to work, existing component identities and key paths must stay stable. SCM repair and service startup run after that removal. The rollback action is registered right after transaction initialization, so after a product rollback it can restore the prior startup, running and recovery state. Placing a rollback action before an early `RemoveExistingProducts` would violate ICE63's execution-script restriction.

Setup creates the advertised shortcut after removing the old product, so uninstalling an old feature can't delete the replacement shortcut. It requires Windows Installer rollback to be enabled (`NOT RollbackDisabled`) and resolves `INSTALLFOLDER` before costing. During component installation, both installer-managed firewall rules (Private and Domain) are renamed and disabled, which keeps their complete native configurations available for rollback. On commit, setup verifies each live replacement rule before it removes the disabled backup. The next run cleans up, idempotently, any orphaned disabled backups that have valid live replacements.

The maintenance step checks that `%ProgramFiles%\EtherBus` and its `drivers` subdirectory have trusted ownership, contain no reparse points, and deny writes to non-admins. It also restricts `%ProgramData%\EtherBus` and any pre-existing sensitive state files to `SYSTEM` + `Administrators` only. Driver setup verifies pinned SHA-256 digests and holds read-only handles on `EtherBus.Service.exe`, `usbip2_ude.{inf,sys,cat}` and `usbip2_filter.{inf,sys,cat}` until it finishes. It stages the package with `pnputil.exe`, then registers the `ROOT\USBIP_WIN2\UDE` root hub directly through SetupAPI (`SetupDiCallClassInstaller` + `UpdateDriverForPlugAndPlayDevices` with `INSTALLFLAG_FORCE | INSTALLFLAG_NONINTERACTIVE`). If binding fails, it cleans up the newly created devnode with `DIF_REMOVE`. Pending driver reboot state lives in a volatile HKLM registry key. Repairs before the reboot therefore still return exit `3010`, and Windows clears the marker automatically on restart. Setup fails on a locked binary, or on a stale one with the same version, so it never runs an older installer protocol. First-party executable versions must increase with each published release.

Uninstalling removes the MSI-owned application files, service, shortcut, and firewall rules. It preserves `%ProgramData%\EtherBus` and installed device-driver packages for reuse. MSI file rollback doesn't cover PnP driver changes. To remove a driver, disconnect the affected peripherals first, then use Device Manager or Windows driver-management tools.

### Migrating a legacy script installation

Setup treats an existing service with no MSI product registration as a legacy installation. It asks you to migrate explicitly, and it won't take ownership of an untracked directory. Try the migration on an authorized test machine first:

1. Close EtherBus and disconnect its forwarded devices. Back up `%ProgramData%\EtherBus` to a location that only administrators can access.
2. Stop `EtherBusService` in Windows Services and wait until it shows **Stopped**. From an elevated terminal, delete its registration using the absolute path `%SystemRoot%\System32\sc.exe`. Leave the existing files alone until the service registration is gone.
3. Move `%ProgramFiles%\EtherBus` to a protected backup directory next to it, then run the release MSI. Keep the old payload and the state backup until acceptance testing passes.

The migration keeps the service state, while portable state in `%LocalAppData%\EtherBus` stays separate. Installation acceptance testing still has to confirm rollback, startup-choice preservation, firewall scope, driver reboot reporting and uninstall retention.

### Windows footprint decision

The release layout keeps two self-contained ReadyToRun single-file bundles. Reference measurements with .NET SDK 10.0.401 for `win-x64`, without PDBs:

| Build | Service bytes | UI bytes |
|---|---:|---:|
| Self-contained single-file | 88,430,457 | 230,709,321 |
| Framework-dependent single-file | 2,665,578 | 32,513,028 |

The complete portable ZIP is ~129 MB and the MSI is ~99 MB.

With `PublishSingleFile=false`, the separate self-contained directories total 262,693,436 bytes. Keeping the first copy of each path reduces that to 178,714,260 bytes across 438 files, but three paths have different contents in the two directories: `WindowsBase.dll`, `System.Diagnostics.EventLog.dll`, and `System.Diagnostics.EventLog.Messages.dll`.

EtherBus keeps the two self-contained single-file bundles. Merging into a shared runtime directory would mean resolving those collisions and servicing hundreds of extra MSI files. Installer hash verification would also have to cover more than a single executable apphost. Framework-dependent delivery on Windows would add a .NET Desktop Runtime prerequisite and an offline bootstrap policy as well. Linux uses framework-dependent packaging with an explicit `dotnet-runtime-10.0` Debian dependency.

To reproduce the alternatives, run `dotnet publish` for each project with `-c Release -r win-x64 -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false`, and set `--self-contained` and `-p:PublishSingleFile` to match each table row. Publish to separate output directories, and compare hashes before you merge identical paths.

### Windows runtime prerequisite design

Two user-mode binaries from `usbip-win2`, `usbip.exe` and `libusbip.dll`, are the only components that need the Visual C++ 2015-2022 Redistributable (x64). Specifically, they need `msvcp140_atomic_wait.dll` (`>= 14.40.0.0`). `EtherBus.Service.exe`, `EtherBus.UI.exe`, `usbip2_ude.sys`, `usbip2_filter.sys` and the bundled `HIDMaestro.Core.dll` have zero user-mode VC++ runtime dependencies. The self-signed UMDF2 driver behind `HIDMaestro.Core.dll` is installed by the elevated installer in the same `--install-driver` step as the USB/IP drivers.

Windows installation follows Microsoft's recommended central-deployment model:

1. The WiX v5 Burn bootstrapper (`EtherBus-Setup.exe`) checks `Installed = 1` and `msvcp140_atomic_wait.dll >= 14.40.0.0`. When the runtime is absent, it fetches Microsoft's official `VC_redist.x64.exe` (`14.51.36231.0`) and verifies its SHA-512 hash. It then installs the embedded `EtherBus.msi`, and Windows Update services MSVC CRT security patches automatically.
2. The standalone `EtherBus.msi` covers WinGet (`Microsoft.VCRedist.2015+.x64` in `PackageDependencies`), GPO/Intune, and offline environments where the redistributable is pre-staged.
3. `WindowsInstallation.cs` sets up the root hub natively through SetupAPI, so driver installation needs no external `devnode.exe` helper. `HIDMaestro.Core.dll` stays bundled inside the service.

References: [Restart Manager integration](https://learn.microsoft.com/windows/win32/msi/using-windows-installer-with-restart-manager), [MSI command-line and reboot behavior](https://learn.microsoft.com/windows/win32/msi/standard-installer-command-line-options), [major-upgrade sequencing](https://docs.firegiant.com/wix/schema/wxs/majorupgrade/), [ICE63 constraints](https://learn.microsoft.com/windows/win32/msi/ice63), [single-file deployment](https://learn.microsoft.com/dotnet/core/deploying/single-file/overview), [Microsoft C++ central deployment](https://learn.microsoft.com/cpp/windows/choosing-a-deployment-method), [WiX v5 Burn bundles](https://docs.firegiant.com/wix/tools/burn/).

## 2. Linux Debian Package (`.deb`, Debian Policy & FHS 3.0)

Build the package with `packaging/debian/build-deb.sh <version> <amd64|arm64> <publish-dir> <out-dir>`. It uses the FHS and merged-`/usr` layout:

- `/usr/lib/etherbus/EtherBus.Service`: daemon binaries, with PDBs stripped.
- `/usr/lib/systemd/system/etherbus.service`: the `systemd` unit, whose sandbox is described below.
- `/usr/share/doc/etherbus-service/copyright`: DEP-5 machine-readable copyright crediting `EtherBus` & `USBAnywhere` under GPL-3.0+, plus the bundled OpenTelemetry and Microsoft.Extensions assemblies.
- `/usr/share/doc/etherbus-service/THIRD-PARTY-NOTICES.md`: third-party license texts. The Windows packages install the same file next to `LICENSE`.
- `/usr/share/doc/etherbus-service/changelog.Debian.gz`

The unit runs as `root` for kernel `usbip` and `/dev/uinput` access. It's sandboxed with `ProtectSystem=strict`, `ProtectHome=true`, `PrivateTmp=true`, `NoNewPrivileges=true`, `RestrictSUIDSGID=true`, `RestrictNamespaces=true`, `ProtectHostname=true`, `RestrictAddressFamilies`, `RuntimeDirectory=etherbus`, `StateDirectory=etherbus` and `ConfigurationDirectory=etherbus`. Review the remaining exposure with `systemd-analyze security etherbus.service`. `ProtectClock=` is left unset because it implies a `DeviceAllow=` rule that would close the device policy around `/dev/uinput`.

The maintainer scripts are POSIX `#!/bin/sh` with `set -e`. `postinst` enables the service only on a fresh install and honors `policy-rc.d`, and `prerm` stops it cleanly. `postrm` relies solely on Essential packages and removes `/var/lib/etherbus` and `/etc/etherbus` only on `purge`.

### systemd hardening results

On Debian 13, setting `CapabilityBoundingSet=` (empty), `DevicePolicy=closed`, `DeviceAllow=/dev/uinput rw`, and `DeviceAllow=char-input rw` reduced the `systemd-analyze security etherbus` exposure score from 6.8 MEDIUM to 4.3 OK. The unit passed `systemd-analyze verify`.

Root ownership provides the access the daemon needs for `usbip-host` and `vhci_hcd` sysfs writes, `/dev/uinput`, `/dev/input/event*`, and the state and socket files. Changing a file's group to the service's own group works without `CAP_CHOWN`, and receiving `NETLINK_KOBJECT_UEVENT` messages needs no `CAP_NET_ADMIN`.

The Raspberry Pi 4B ran [Tier 0](TESTING.md#3-deterministic-raspberry-pi-4b-hardware-in-the-loop-hil-suite) without USB fixtures attached:

| Trial (drop-in on top of the packaged unit) | Pi Tier 0 | Pi `uinput` slot via IPC | Pi SIGKILL and restart recovery | Netlink monitor |
| --- | --- | --- | --- | --- |
| Control (no change) | 7/7 | pass | pass | active |
| `CapabilityBoundingSet=` | 7/7 | pass | pass | active |
| `DevicePolicy=closed` + `DeviceAllow` pair | 7/7 | pass | pass | active |
| Both combined (adopted) | 7/7 | pass | pass | active |

The adopted unit also passed the Linux VM loopback harness, `scripts/vm/Invoke-LinuxVmHarness.ps1 -Action Test`. The harness covers a real `usbip-host` bind, `vhci_hcd` attach, serial echo, SIGKILL orphan recovery, keepalive blackhole recovery and a stale `match_busid` swap. A `/dev/uinput` slot also mounted and was removed through the service IPC with `CapEff=0` and no warnings in the journal. In a negative control, the closed device policy denied other character devices while `/dev/urandom` kept working. As a baseline, the unchanged unit passed the same loopback harness.

If you change the unit, keep these points in mind:

- Don't add `ProtectClock=`. It injects a `DeviceAllow=` rule that closes the device policy without admitting `/dev/uinput`, so `/dev/uinput` would be denied.
- systemd resolves `DeviceAllow=/dev/uinput` when the service starts. Debian's static device node keeps that path present even while the `uinput` module is unloaded, and the kernel autoloads the module on first open. Running `modprobe uinput` after start therefore still works, which was verified in the VM.
- Without capabilities, root can't override file permissions. Files under `/etc/etherbus` and `/var/lib/etherbus` must be owned by root or readable by group `etherbus`. The service can't read a file with mode `0600` that another user owns. This case was reasoned from the code and hasn't been exercised.
- Physical USB bind wasn't tested on the Pi itself because no fixtures were attached. The equivalent kernel path ran in the VM harness.
- `ProtectKernelTunables=` and `PrivateDevices=` were neither trialed nor adopted. systemd documents the first as making `/sys` read-only, which would block the `usbip-host` and `vhci_hcd` sysfs writes. The second hides `/dev/uinput`.

## 3. Android TV / Shield APK (`com.etherbus.android`)

To install EtherBus, download `EtherBus-v*-android-release.apk` from [GitHub Releases](https://github.com/daVinci2793/etherbus/releases/latest) or add `https://github.com/daVinci2793/etherbus` to Obtainium. On a device with Obtainium installed, the [badge in the README](../README.md#android-tv-or-nvidia-shield) opens the import screen. For Google TV and Fire TV, see [Obtainium's installation instructions](https://github.com/ImranR98/Obtainium#google-tv-or-fire-tv).

The SHA-256 fingerprint below identifies the certificate that signed the v2.6.0 release APK. Before sideloading, compare it with **Certificate Hash** in Obtainium or run `apksigner verify --print-certs EtherBus-v2.6.0-android-release.apk` from the Android SDK. `apksigner` prints the certificate digest in lowercase without colons.

```text
5C:6E:DA:76:5B:E8:F1:E9:BB:65:CF:19:A5:2E:81:C6:4C:3B:F0:B8:36:5B:71:6D:62:D4:25:87:57:E7:88:B4
5c6eda765be8f1e9bb65cf19a52e81c64c3bf0b8365b716d62d4258757e788b4
```

If Google Play Protect recommends a scan, choose **Scan app**. If Obtainium reports a GitHub API rate limit, wait for the limit to reset or configure a read-only GitHub token in Obtainium.

In an Android 17 emulator, Obtainium 1.7.6 updated EtherBus from v1.1.0 to v2.6.0 in place.

For a local build, `.\dev.ps1 android-publish` minifies the APK with R8, strips native debug symbols, and signs it locally with `apksigner` (APK Signature Schemes v2/v3). CI release builds enable Schemes v2/v3/v4 in `android/app/build.gradle.kts`.

## 4. Automated GitHub Releases

Merging the Release Please PR starts the exact-SHA platform builds in `.github/workflows/release.yml`. Publication waits until every platform build and attestation gate passes. A recovery dispatch runs on the release tag itself; see [the release process](RELEASE.md).
