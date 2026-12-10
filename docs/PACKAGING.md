# EtherBus Packaging & Distribution Guide

EtherBus packages follow upstream Microsoft **WinGet** / Windows Installer (MSI) guidelines and **Debian Policy Manual v4.7** / **FHS 3.0** standards so every release artifact is audit-ready and package-manager-compliant.

## 1. Windows Installer (WiX v5 `.msi`, WinGet-Ready)

- **Project**: `packaging/windows/EtherBus.Installer.wixproj` + `Package.wxs` (`WixToolset.Sdk` 5.0.2, `WixToolset.Firewall.wixext`, `WixToolset.UI.wixext`).
- **Build locally**:
  ```powershell
  .\dev.ps1 win-publish
  .\dev.ps1 win-msi
  ```
- **WinGet / MSI Compliance**:
  - `Scope="perMachine"` into `%ProgramFiles%\EtherBus` with stable `UpgradeCode` (`{E7B4C910-6A22-4F58-B8D3-2F49E1C0A111}`) and `<MajorUpgrade>` (clean in-place upgrades, downgrades blocked).
  - Full Add/Remove Programs metadata (`Publisher`, `ARPURLINFOABOUT`, `ARPHELPLINK`, `ARPCOMMENTS`).
  - Native `ServiceInstall` + `ServiceControl` for Session 0 `EtherBusService` (`LocalSystem`, automatic start, clean stop/remove on upgrade & uninstall).
  - Native `FirewallException` for inbound UDP `3245` scoped to `EtherBus.Service.exe`.
  - Unattended / silent installation (required by WinGet):
    ```powershell
    msiexec /i EtherBus-v1.1.1-win-x64.msi /qn /norestart
    msiexec /x EtherBus-v1.1.1-win-x64.msi /qn /norestart
    ```
- **Reference WinGet Manifest**: `packaging/winget/EtherBus.EtherBus.yaml` (WinGet v1.6.0 singleton schema).

## 2. Linux Debian Package (`.deb`, Debian Policy & FHS 3.0)

- **Builder**: `packaging/debian/build-deb.sh <version> <amd64|arm64> <publish-dir> <out-dir>`
- **FHS & Merged-`/usr` Layout**:
  - `/usr/lib/etherbus/EtherBus.Service` (daemon binaries, PDBs stripped)
  - `/usr/lib/systemd/system/etherbus.service` (hardened `systemd` unit running as `root` for kernel `usbip` and `/dev/uinput` access, sandboxed with `ProtectSystem=strict`, `ProtectHome=true`, `PrivateTmp=true`, `RuntimeDirectory=etherbus`, `StateDirectory=etherbus`, `ConfigurationDirectory=etherbus`)
  - `/usr/share/doc/etherbus-service/copyright` (DEP-5 machine-readable copyright crediting `EtherBus` & `USBAnywhere` under GPL-3.0+)
  - `/usr/share/doc/etherbus-service/changelog.Debian.gz`
- **Maintainer Scripts**: POSIX `#!/bin/sh` with `set -e` (`postinst` enables only on fresh install and honors `policy-rc.d`; `prerm` stops cleanly; `postrm` relies solely on Essential packages and removes `/var/lib/etherbus` and `/etc/etherbus` only on `purge`).

## 3. Android TV / Shield APK (`com.etherbus.android`)

- Built via `.\dev.ps1 android-publish` (R8 minified, native debug symbols stripped, v2/v3/v4 APK signature).
- Compatible with **Obtainium** tracking GitHub Releases once the repository is public (or via a read-only GitHub token).

## 4. Automated GitHub Releases

Pushing a SemVer tag (`vX.Y.Z`) triggers `.github/workflows/release.yml`, which builds Windows (`.msi` + portable `.zip`), Linux (`amd64` + `arm64` `.deb`), Android (`.apk`), and `SHA256SUMS.txt` and publishes them to GitHub Releases.
