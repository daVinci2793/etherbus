<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/branding/etherbus-banner-dark.svg">
  <img alt="EtherBus - Open-Source USB over IP" src="docs/assets/branding/etherbus-banner-light.svg" width="100%">
</picture>

EtherBus shares physical USB peripherals across a local network using standard USB/IP, and keeps virtual gamepads mounted on Windows and Linux so wireless controllers hold stable player slots across sleep and wake.

## How it works

1. **Generic USB over IP (`TCP 3240`)**: Forwards USB Control, Bulk, Interrupt, and (through the Android `usbfs` JNI bridge) Isochronous transfers straight into native OS drivers (`usbip-win2` on Windows, `vhci_hcd` on Linux) with low-latency socket and reaper-thread scheduling. Recommended for wired force-feedback steering wheels, flight sticks/HOTAS, cameras, 3D printers, audio interfaces, and opt-in storage.
2. **Persistent Virtual Gamepad Slots (`UDP 3245`, optional)**: Mounts 1 to 4 virtual controllers in Session 0 on Windows (**HIDMaestro** UMDF2, MIT, with rumble across Xbox 360, Xbox One/Series, DualSense, and Switch Pro profiles) or `/dev/uinput` on Linux (axes, buttons, D-pad, and `EV_FF` rumble). Physical USB XInput controllers stream HMAC-SHA256 authenticated input at their native polling rate while the virtual pads stay mounted across dock, sleep, and wake cycles.

> **Network scope**: Standard USB/IP (`TCP 3240`) and read-only discovery (`TCP 3241`) run in plaintext. Configuration uses paired, certificate-pinned TLS (`TCP 3246`). Use a trusted private LAN or WireGuard/Tailscale for USB data and gamepad-payload confidentiality. See [Control pairing](docs/CONTROL-PAIRING.md).

## Platform Support

| Platform | Role | Backends / Drivers | Packaging |
| --- | --- | --- | --- |
| **Windows 11 (x64)** | USB/IP Client + Persistent Gamepads | `usbip-win2` VHCI + `HIDMaestro` (UMDF2) | WiX v5 `Setup.exe`, `.msi`, Portable `.zip` |
| **Linux (x64 / arm64)** | USB/IP Client, Host (`both`), + Persistent Gamepads | Kernel `vhci_hcd`, `usbip-host`, `/dev/uinput` | Debian `.deb` (`systemd`, `etherbus-cli`), Docker |
| **Android TV / Shield** | USB/IP Host + UDP XInput Producer | Native `usbfs` JNI + Direct `UsbManager` | Signed R8 Release `.apk` |

*Linux Host mode (`role: host` or `both` via `/etc/etherbus/hub.json` and `etherbus-cli`) is documented in [Linux operation](docs/LINUX.md).*

Current local verification and outstanding installation/hardware acceptance are
tracked in [Audit remediation](docs/AUDIT-REMEDIATION.md).

## Install

```powershell
# Windows (recommended): interactive or quiet bootstrapper (auto-installs VC++ x64 if missing)
.\EtherBus-v2.0.0-win-x64-Setup.exe /install /quiet /norestart

# Windows (WinGet / enterprise GPO): standalone MSI (requires VC++ 2015-2022 x64 14.40+)
msiexec /i EtherBus-v2.0.0-win-x64.msi /qn /norestart
```

```bash
# Linux (Debian, Ubuntu, Raspberry Pi OS; use the arm64 package on Pi/SBC; requires dotnet-runtime-10.0)
sudo apt update && sudo apt install ./etherbus-service_2.0.0-1_amd64.deb usbip
```

- **Linux prerequisites and upgrades**: Follow the distribution-specific runtime feed and state migration guidance in [Linux operation](docs/LINUX.md).
- **Windows prerequisites and servicing**: `EtherBus-Setup.exe` automatically installs Microsoft Visual C++ 2015-2022 Redistributable (x64) when needed for `usbip-win2` and installs `EtherBus.msi`. Standalone MSI users can pre-install via `winget install Microsoft.VCRedist.2015+.x64`. See [Packaging](docs/PACKAGING.md) for routed-peer firewall scope, script wrappers, and legacy migration.
- **NVIDIA Shield / Android TV**: Download the release APK (`com.etherbus.android`) from GitHub Releases or track releases in Obtainium.

## Architecture

- **`EtherBus.Core` (.NET 10) & `android:core` (Kotlin JVM)**: Self-contained domain libraries using explicit `Result<T>` / `CoreResult<T>` types and fast JVM/xUnit test suites.
- **`EtherBus.Service`**: Headless background daemon (Windows Session 0 Service, Linux `systemd`, or managed sidecar) speaking over ACL-hardened Named Pipes or Unix Domain Sockets.
- **`EtherBus.UI`**: Windows 11 Fluent desktop client running as a standard user account (`asInvoker`).
- **Storage safety**: Android TV Mass Storage (`0x08`) drives stay local by default and require explicit opt-in on the host before sharing.

## Development (`dev.ps1`)

```powershell
.\dev.ps1 doctor            # Verify portable toolchain (.NET 10, JDK 21, Android SDK, adb, scrcpy)
.\dev.ps1 test-all          # Run all Windows (.NET 10 xUnit) and Android (:core + :app JVM) unit tests
.\dev.ps1 style-check       # Check .NET/Kotlin formatting and Android lint
.\dev.ps1 style-fix         # Apply the repository's .NET and Kotlin formatters
.\dev.ps1 win-publish       # Build ReadyToRun Windows release + portable ZIP
.\dev.ps1 win-msi           # Build WinGet-compliant WiX v5 MSI installer
.\dev.ps1 win-bundle        # Build WiX v5 Burn Setup.exe bootstrapper (auto-chains VC++ x64)
.\dev.ps1 android-publish   # Build R8-minified Android Release APK
.\dev.ps1 linux-docker-test # Build and smoke-test EtherBus.Service in Linux Docker
```

Build the .NET solution and installer custom-action project before the first
style check so their restore assets exist. `.editorconfig` and `.gitattributes`
define shared whitespace and line endings. CI runs `dotnet format` and pinned
Spotless/ktfmt checks; Linux packaging also runs shellcheck. Android uses JDK 21
for Gradle and compilation while retaining Java/JVM 17 bytecode compatibility.

`windows/` contains the cross-platform .NET workspace and Windows-only UI/tools;
the root `global.json` selects .NET 10. For a read-only Windows controller check:

```powershell
dotnet run --file windows\scripts\Monitor-Gamepads.cs -- --seconds 30
```

The monitor reads all four XInput slots. Authenticated input injection is covered
by the loopback test suite; physical controller behavior uses the acceptance
scenarios in Spec 001.

## License & Attribution

Licensed under **GNU GPL v3.0** (see `LICENSE`). Fork and architectural continuation of [USBAnywhere](https://github.com/oscarlosu-lab/USBAnywhere) and [USBAnywhere-Android](https://github.com/oscarlosu-lab/USBAnywhere-Android) by SnakeFoxu (`oscarlosu-lab`). Uses HIDMaestro (MIT), usbip-win2 (GPL v3.0), and WPF-UI (MIT).
