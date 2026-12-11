<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/branding/etherbus-banner-dark.svg">
  <img alt="EtherBus - Open-Source USB over IP" src="docs/assets/branding/etherbus-banner-light.svg" width="100%">
</picture>

EtherBus shares physical USB peripherals across a local network using standard USB/IP, and keeps virtual gamepads mounted on Windows and Linux so wireless controllers hold stable player slots across sleep and wake.

## How it works

1. **Generic USB over IP (`TCP 3240`)**: Forwards USB Control, Bulk, Interrupt, and (through the Android `usbfs` JNI bridge) Isochronous transfers straight into native OS drivers (`usbip-win2` on Windows, `vhci_hcd` on Linux). Works with cameras, 3D printers, audio interfaces, DualSense and Switch Pro controllers, steering wheels, and opt-in storage.
2. **Persistent Virtual Gamepad Slots (`UDP 3245`, optional)**: Mounts 1 to 4 virtual Xbox 360 controllers in Session 0 on Windows (**HIDMaestro** UMDF2, MIT) or `/dev/uinput` on Linux (axes, buttons, and D-pad). Physical USB XInput controllers stream HMAC-SHA256 authenticated input at their native polling rate while the virtual pads stay mounted across dock, sleep, and wake cycles.

> **Network scope**: Standard USB/IP (`TCP 3240`) and the `TCP 3241` control channel run in plaintext. Use EtherBus on a trusted private LAN or over a WireGuard or Tailscale tunnel.

## Platform Support

| Platform | Role | Backends / Drivers | Packaging |
|---|---|---|---|
| **Windows 11 (x64)** | USB/IP Client + Persistent Gamepads | `usbip-win2` VHCI + `HIDMaestro` (UMDF2) | WiX v5 `.msi`, Portable `.zip` |
| **Linux (x64 / arm64)** | USB/IP Client + Persistent Gamepads | Kernel `vhci_hcd` + `/dev/uinput` | Debian `.deb` (`systemd`), Docker |
| **Android TV / Shield** | USB/IP Host + UDP XInput Producer | Native `usbfs` JNI + Direct `UsbManager` | Signed R8 Release `.apk` |

*Planned: Headless Linux / Raspberry Pi USB Host mode and mutual-TLS control-plane encryption.*

## Install

```powershell
# Windows: silent MSI install (registers Session 0 EtherBusService, Firewall rule, and Start Menu shortcut)
msiexec /i EtherBus-v1.1.1-win-x64.msi /qn /norestart
```

```bash
# Linux (Debian, Ubuntu, Raspberry Pi OS; use the arm64 package on Pi/SBC; requires dotnet-runtime-10.0)
sudo apt update && sudo apt install ./etherbus-service_1.1.1-1_amd64.deb usbip
```

- **NVIDIA Shield / Android TV**: Download the release APK (`com.etherbus.android`) from GitHub Releases or track releases in Obtainium.

## Architecture

- **`EtherBus.Core` (.NET 10)**: Self-contained pure domain library using explicit `Result<T>` types, immutable `ServiceSnapshot` state, and fast xUnit tests.
- **`EtherBus.Service`**: Headless background daemon (Windows Session 0 Service, Linux `systemd`, or managed sidecar) speaking over ACL-hardened Named Pipes or Unix Domain Sockets.
- **`EtherBus.UI`**: Windows 11 Fluent desktop client running as a standard user account (`asInvoker`).
- **Android TV Server (`com.etherbus.android`)**: 10-foot Material 3 TV app exporting local USB devices over USB/IP and streaming authenticated XInput frames; Mass Storage (`0x08`) drives stay local by default and require explicit opt-in on the host before sharing.

## Development (`dev.ps1`)

```powershell
.\dev.ps1 doctor            # Verify portable toolchain (.NET 10, JDK 21, Android SDK, adb, scrcpy)
.\dev.ps1 test-all          # Run all Windows (.NET 10 xUnit) and Android (JVM) unit tests
.\dev.ps1 win-publish       # Build ReadyToRun Windows release + portable ZIP
.\dev.ps1 win-msi           # Build WinGet-compliant WiX v5 MSI installer
.\dev.ps1 android-publish   # Build R8-minified Android Release APK
.\dev.ps1 linux-docker-test # Build and smoke-test EtherBus.Service in Linux Docker
```

## License & Attribution

Licensed under **GNU GPL v3.0** (see `LICENSE`). Fork and architectural continuation of [USBAnywhere](https://github.com/oscarlosu-lab/USBAnywhere) and [USBAnywhere-Android](https://github.com/oscarlosu-lab/USBAnywhere-Android) by SnakeFoxu (`oscarlosu-lab`). Uses HIDMaestro (MIT), usbip-win2 (GPL v3.0), and WPF-UI (MIT).
