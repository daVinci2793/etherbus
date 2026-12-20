# EtherBus Packaging & Distribution Guide

MSI owns Windows installation and servicing. Debian packages own Linux service
integration. Build checks and target-machine acceptance are tracked separately in
[Audit remediation](AUDIT-REMEDIATION.md).

## 1. Windows Installer (WiX v5 Burn `Setup.exe` + `.msi`, WinGet-Ready)

- **Projects**:
  - Standalone MSI: `packaging/windows/EtherBus.Installer.wixproj` + `Package.wxs` (`WixToolset.Sdk` 5.0.2, `WixToolset.Firewall.wixext`, `WixToolset.UI.wixext`, `WixToolset.Util.wixext`).
  - Interactive Burn Bootstrapper: `packaging/windows-bundle/EtherBus.Bundle.wixproj` + `Bundle.wxs` (`WixToolset.Bal.wixext`, `WixToolset.Util.wixext`, native x64).
- **Build locally**:

  ```powershell
  .\dev.ps1 win-publish
  .\dev.ps1 win-msi
  .\dev.ps1 win-bundle
  ```

- **Interactive vs. Enterprise / WinGet Delivery**:
  - **`EtherBus-vX.Y.Z-win-x64-Setup.exe` (recommended for desktop users)**: Detects `Microsoft Visual C++ 2015-2022 Redistributable (x64)` (`msvcp140_atomic_wait.dll >= 14.40.0.0`), downloads and SHA-512 verifies Microsoft's official `VC_redist.x64.exe` (`14.51.36231.0`, central deployment serviced by Windows Update) when absent, then installs the embedded `EtherBus.msi` under a single Add/Remove Programs entry. Supports quiet automation (`/install /quiet /norestart`, `/uninstall /quiet /norestart`) and forwards `ETHERBUS_FIREWALL_REMOTE_ADDRESSES="..."`.
  - **`EtherBus-vX.Y.Z-win-x64.msi` (WinGet, GPO, Intune, offline installs)**: `Scope="perMachine"` into `%ProgramFiles%\EtherBus` with stable `UpgradeCode` (`{E7B4C910-6A22-4F58-B8D3-2F49E1C0A111}`) and `<MajorUpgrade>` (clean in-place upgrades, downgrades blocked). Prerequisite launch checks verify `.NET Framework 4.8+` (for the installer custom-action shim) and `Microsoft Visual C++ 2015-2022 Redistributable (x64)` `14.40+` (`msvcp140_atomic_wait.dll`, required by `usbip-win2` `usbip.exe` and `libusbip.dll`; install via `EtherBus-Setup.exe`, `winget install Microsoft.VCRedist.2015+.x64`, or `https://aka.ms/vs/17/release/vc_redist.x64.exe`).
  - **Lifecycle guidance**: Stick to either `EtherBus-Setup.exe` or standalone `.msi` (WinGet/GPO) for upgrades on a given machine. Upgrading a standalone `.msi` with a newer `Setup.exe` transitions cleanly into Burn management; upgrading a Burn-installed machine directly with a standalone `.msi` leaves the older Burn entry in Add/Remove Programs until uninstalled.
  - Full Add/Remove Programs metadata (`Publisher`, `ARPURLINFOABOUT`, `ARPHELPLINK`, `ARPCOMMENTS`).
  - Native `ServiceInstall` + `ServiceControl` for Session 0 `EtherBusService`
    (`LocalSystem`). The installed maintenance helper configures delayed automatic
    start and recovery: restart after 5 seconds, restart after 5 seconds, then stop
    retrying, with a one-day reset interval. Repair preserves manual/disabled startup.
  - Inbound UDP `3245` is scoped to the service executable on private/domain profiles,
    with `LocalSubnet` as the default remote scope. Supply
    `ETHERBUS_FIREWALL_REMOTE_ADDRESSES="192.0.2.10,198.51.100.0/24"` for explicitly
    approved routed peers. The scope is preserved on subsequent upgrades.
  - Unattended / silent installation (required by WinGet):

    ```powershell
    msiexec /i EtherBus-v2.0.0-win-x64.msi /qn /norestart
    msiexec /x EtherBus-v2.0.0-win-x64.msi /qn /norestart
    ```

- **WinGet Submission**: Generate manifests from the published MSI using the
  [release-specific procedure](../packaging/winget/README.md). Installer hashes
  and product codes come from that release's artifact.

### Windows lifecycle

The desktop installation button opens a locally downloaded MSI and closes its
owned portable engine and window. Reopen EtherBus from the Start menu after setup.
The PowerShell scripts are wrappers around `msiexec`, rather than independent
service installers:

```powershell
.\Install-EtherBus.ps1 -MsiPath .\EtherBus-v2.0.0-win-x64.msi
.\Uninstall-EtherBus.ps1
```

Both wrappers accept `-Quiet` and `-WhatIf`; `Install-EtherBus.ps1` also accepts
`-ExpectedSha256` and `-AllowUnsigned`, verifies Authenticode signatures when
present, and holds a read-only handle on the MSI across verification and
execution. Windows Installer requests elevation. Exit `3010` means success with a
required restart; `/norestart` and the package's default reboot suppression leave
the timing to the administrator. MSI uses Restart Manager for files in use, rather
than terminating every process with the same name.

On a Windows desktop, check clean startup and shutdown against the installed or
published UI before hardware acceptance:

```powershell
.\windows\scripts\Test-DesktopLifecycle.ps1 -ExecutablePath 'C:\Program Files\EtherBus\EtherBus.UI.exe'
```

The check opens its own windows and closes them immediately and after polling has
started. Each process must exit with code zero within 15 seconds. Run it with
existing EtherBus windows closed and no active forwarded devices.

The installer-only DTF custom-action shim targets .NET Framework 4.8, included with
Windows 11. Product code remains .NET 10 and self-contained. SCM access uses
SDK-generated Win32 bindings. Driver maintenance has a five-minute outer watchdog
and a kill-on-close Job Object; the helper waits for job assignment before creating
children. Driver staging failures fail the transaction instead of reporting success.
The root hub is created only when absent.

Major upgrades remove the old product after `InstallExecute`, inside the
transaction. Existing component identities and key paths must remain stable for
reference counting. SCM repair and service startup run after that removal.
The rollback action is registered immediately after transaction initialization
so it can restore the prior startup, running and recovery state after the product
rollback. Placing a rollback action before an early `RemoveExistingProducts`
would violate ICE63's execution-script restriction.

The advertised shortcut is created after old-product removal so an old feature's
uninstall cannot remove the replacement shortcut. Setup requires Windows
Installer rollback to be enabled (`NOT RollbackDisabled`) and resolves
`INSTALLFOLDER` before costing. Both installer-managed firewall rules (Private
and Domain) are renamed and disabled during component installation, preserving
their complete native configurations for rollback. On commit, each live
replacement rule is verified before its disabled backup is removed, and orphaned
disabled backups with valid live replacements are cleaned idempotently on the
next run.

Maintenance validates `%ProgramFiles%\EtherBus` and its `drivers` subdirectory for
trusted ownership, absence of reparse points, and non-admin write denial, and
hardens both `%ProgramData%\EtherBus` and pre-existing sensitive state files to
`SYSTEM` + `Administrators` only. Driver setup verifies pinned SHA-256 digests,
holds read-only handles on `EtherBus.Service.exe` and `usbip2_ude.{inf,sys,cat}`
through execution, stages the package via `pnputil.exe`, and registers the
`ROOT\USBIP_WIN2\UDE` root hub directly through SetupAPI (`SetupDiCallClassInstaller`
+ `UpdateDriverForPlugAndPlayDevices` with `INSTALLFLAG_FORCE | INSTALLFLAG_NONINTERACTIVE`),
cleaning up the newly created devnode via `DIF_REMOVE` if binding fails. Pending
driver reboot state lives in a volatile HKLM registry key so pre-reboot repairs
preserve exit `3010` and Windows clears the marker automatically after restart. A locked or
same-version stale binary fails setup rather than running an older installer
protocol. First-party executable versions must increase with each published
release.

Uninstallation removes MSI-owned application files, the service, shortcut and
firewall rules. `%ProgramData%\EtherBus` and installed device-driver packages remain
for deliberate recovery or reuse. PnP driver changes are outside MSI file rollback.
Use Device Manager and Windows driver-management tools for intentional driver
removal after disconnecting affected peripherals.

### Migrating a legacy script installation

An existing service without an MSI product registration is treated as a legacy
installation. Setup asks for explicit migration rather than taking ownership of an
untracked directory. On an authorized test machine first:

1. Close EtherBus and disconnect its forwarded devices. Back up
   `%ProgramData%\EtherBus` into an administrator-only location.
2. Stop `EtherBusService` using Windows Services and confirm **Stopped**. From an
   elevated terminal, delete its registration with the absolute
   `%SystemRoot%\System32\sc.exe` path. Keep the existing files until the service
   registration has disappeared.
3. Move `%ProgramFiles%\EtherBus` to a protected sibling backup directory, then run
   the release MSI. Keep the prior payload and state backup until acceptance passes.

This migration preserves the service state; portable `%LocalAppData%\EtherBus`
state remains separate. Rollback, startup-choice preservation, firewall scope,
driver reboot reporting and uninstall retention require installation acceptance.

### Windows footprint decision

The release layout retains two self-contained ReadyToRun single-file bundles.
Reference measurements with .NET SDK 10.0.401 and `win-x64` (without PDBs):

| Build | Service bytes | UI bytes |
|---|---:|---:|
| Self-contained single-file | 88,430,457 | 230,709,321 |
| Framework-dependent single-file | 2,665,578 | 32,513,028 |

The complete portable ZIP is ~129 MB and the MSI is ~99 MB.

A shared self-contained directory layout (`PublishSingleFile=false`) was also
measured: separate folders total 262,693,436 bytes, and a first-wins union is
178,714,260 bytes across 438 files, with differing binaries at `WindowsBase.dll`,
`System.Diagnostics.EventLog.dll`, and `System.Diagnostics.EventLog.Messages.dll`.

EtherBus retains the two self-contained single-file bundles because merging a
shared runtime directory requires resolving those collisions, servicing hundreds
of additional MSI files, and expanding installer hash verification beyond a
single executable apphost. Framework-dependent Windows delivery would also add a
.NET Desktop Runtime prerequisite and offline bootstrap policy. Linux uses
framework-dependent packaging with an explicit `dotnet-runtime-10.0` Debian
dependency.

Reproduce the alternatives with `dotnet publish` for each project using
`-c Release -r win-x64 -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false`;
set `--self-contained` and `-p:PublishSingleFile` for the corresponding row.
Use separate output directories and compare hashes before merging equal paths.

### Windows runtime prerequisite design

Only `usbip-win2`'s two user-mode C++ runtime binaries (`usbip.exe` and
`libusbip.dll`) require the Visual C++ 2015-2022 Redistributable (x64),
specifically `msvcp140_atomic_wait.dll` (`>= 14.40.0.0`). `EtherBus.Service.exe`,
`EtherBus.UI.exe`, `usbip2_ude.sys`, and the bundled `HIDMaestro.Core.dll`
(whose self-signed UMDF2 driver is installed by the elevated installer in the same
`--install-driver` step as the USB/IP drivers)
have zero user-mode VC++ runtime dependencies.

Windows installation uses Microsoft's recommended central-deployment model:

1. **WiX v5 Burn bootstrapper (`EtherBus-Setup.exe`)** checks `Installed = 1`
   and `msvcp140_atomic_wait.dll >= 14.40.0.0`, fetches and SHA-512 verifies
   Microsoft's official `VC_redist.x64.exe` (`14.51.36231.0`) when absent, and
   installs the embedded `EtherBus.msi` so Windows Update services MSVC CRT
   security patches automatically.
2. **Standalone `EtherBus.msi`** remains available for WinGet
   (`Microsoft.VCRedist.2015+.x64` in `PackageDependencies`), GPO/Intune, and
   offline environments where the redistributable is pre-staged.
3. **Native SetupAPI root-hub setup** in `WindowsInstallation.cs` eliminates the
   external `devnode.exe` helper during driver installation while keeping
   `HIDMaestro.Core.dll` bundled inside the service.

References: [Restart Manager integration](https://learn.microsoft.com/windows/win32/msi/using-windows-installer-with-restart-manager),
[MSI command-line and reboot behavior](https://learn.microsoft.com/windows/win32/msi/standard-installer-command-line-options),
[major-upgrade sequencing](https://docs.firegiant.com/wix/schema/wxs/majorupgrade/),
[ICE63 constraints](https://learn.microsoft.com/windows/win32/msi/ice63),
[single-file deployment](https://learn.microsoft.com/dotnet/core/deploying/single-file/overview),
[Microsoft C++ central deployment](https://learn.microsoft.com/cpp/windows/choosing-a-deployment-method),
[WiX v5 Burn bundles](https://docs.firegiant.com/wix/tools/burn/).

## 2. Linux Debian Package (`.deb`, Debian Policy & FHS 3.0)

- **Builder**: `packaging/debian/build-deb.sh <version> <amd64|arm64> <publish-dir> <out-dir>`
- **FHS & Merged-`/usr` Layout**:
  - `/usr/lib/etherbus/EtherBus.Service` (daemon binaries, PDBs stripped)
  - `/usr/lib/systemd/system/etherbus.service` (`systemd` unit running as `root` for kernel `usbip` and `/dev/uinput` access, sandboxed with `ProtectSystem=strict`, `ProtectHome=true`, `PrivateTmp=true`, `NoNewPrivileges=true`, `RestrictSUIDSGID=true`, `RestrictNamespaces=true`, `ProtectHostname=true`, `RestrictAddressFamilies`, `RuntimeDirectory=etherbus`, `StateDirectory=etherbus`, `ConfigurationDirectory=etherbus`; review the remaining exposure with `systemd-analyze security etherbus.service`. `ProtectClock=` is not set because it implies a `DeviceAllow=` rule that would close the device policy around `/dev/uinput`)
  - `/usr/share/doc/etherbus-service/copyright` (DEP-5 machine-readable copyright crediting `EtherBus` & `USBAnywhere` under GPL-3.0+, plus the bundled OpenTelemetry and Microsoft.Extensions assemblies)
  - `/usr/share/doc/etherbus-service/THIRD-PARTY-NOTICES.md` (third-party license texts; the Windows packages install the same file next to `LICENSE`)
  - `/usr/share/doc/etherbus-service/changelog.Debian.gz`
- **Maintainer Scripts**: POSIX `#!/bin/sh` with `set -e` (`postinst` enables only on fresh install and honors `policy-rc.d`; `prerm` stops cleanly; `postrm` relies solely on Essential packages and removes `/var/lib/etherbus` and `/etc/etherbus` only on `purge`).

### systemd hardening results

The unit adds `CapabilityBoundingSet=` (empty), `DevicePolicy=closed`, `DeviceAllow=/dev/uinput rw` and `DeviceAllow=char-input rw` on top of the existing sandbox. `systemd-analyze security etherbus` drops from 6.8 MEDIUM to 4.3 OK. The unit passes `systemd-analyze verify` on Debian 13. These lines were derived from the Linux code paths rather than guessed: every privileged operation (sysfs `usbip-host`/`vhci_hcd` writes, `/dev/uinput`, `/dev/input/event*`, state and socket files) relies on root ownership, not capabilities. `chown` to the service's own group works without `CAP_CHOWN`, and `NETLINK_KOBJECT_UEVENT` receive needs no `CAP_NET_ADMIN`.

| Trial (drop-in on top of the packaged unit) | Pi Tier 0 | Pi `uinput` slot via IPC | Pi SIGKILL and restart recovery | Netlink monitor |
| --- | --- | --- | --- | --- |
| Control (no change) | 7/7 | pass | pass | active |
| `CapabilityBoundingSet=` | 7/7 | pass | pass | active |
| `DevicePolicy=closed` + `DeviceAllow` pair | 7/7 | pass | pass | active |
| Both combined (adopted) | 7/7 | pass | pass | active |

The adopted unit also passed the Linux VM loopback harness (`scripts/vm/Invoke-LinuxVmHarness.ps1 -Action Test`: real `usbip-host` bind, `vhci_hcd` attach, serial echo, SIGKILL orphan recovery, keepalive blackhole recovery, stale `match_busid` swap) and a `/dev/uinput` slot mount and removal through the service IPC with `CapEff=0` and no warnings in the journal. A negative control confirmed that the closed device policy denies other character devices while `/dev/urandom` still works. The unchanged unit passed the same loopback harness as the baseline.

Things to know when changing this area:

- Do not add `ProtectClock=`: it injects a `DeviceAllow=` rule that closes the device policy without admitting `/dev/uinput`, and `/dev/uinput` would be denied.
- `DeviceAllow=/dev/uinput` is resolved when the service starts. Debian's static device node keeps it present even when the `uinput` module is unloaded, and the kernel autoloads the module on first open, so `modprobe uinput` after start still works (verified in the VM).
- With no capabilities, root cannot override file permissions. Files under `/etc/etherbus` and `/var/lib/etherbus` must be owned by root (or be group `etherbus` readable); a file owned by another user with mode `0600` is not readable by the service. This case was reasoned from the code and not exercised.
- Physical USB bind on the Pi itself was not tested because no fixtures were attached; the equivalent kernel path ran in the VM harness.
- Not adopted and not trialed: `ProtectKernelTunables=` (systemd documents it as making `/sys` read-only, which would block the `usbip-host` and `vhci_hcd` sysfs writes) and `PrivateDevices=` (hides `/dev/uinput`).

## 3. Android TV / Shield APK (`com.etherbus.android`)

- Built via `.\dev.ps1 android-publish` (R8 minified, native debug symbols stripped, v2/v3/v4 APK signature).
- Compatible with **Obtainium** tracking GitHub Releases once the repository is public (or via a read-only GitHub token).

## 4. Automated GitHub Releases

Merging the Release Please PR starts the exact-SHA platform builds in
`.github/workflows/release.yml`. Publication waits for every platform and
attestation gate. Recovery dispatch runs on the release tag itself; see
[the release process](RELEASE.md).
