# EtherBus

**Open-Source USB over IP for Windows, Linux, and Android TV.**

EtherBus is a functional-first, least-privilege architectural continuation and hard fork of [`oscarlosu-lab/USBAnywhere`](https://github.com/oscarlosu-lab/USBAnywhere) and [`oscarlosu-lab/USBAnywhere-Android`](https://github.com/oscarlosu-lab/USBAnywhere-Android), licensed under **GNU GPL v3.0**.

## Architecture

- **`EtherBus.Core`** (`net10.0`): Pure functional domain core (`Result<T>`, immutable `ServiceSnapshot`, fail-closed `HardwareId` favorite resolution, deterministic VHCI sleep/stream reconciliation, `GamepadSlotRouter`, HMAC-SHA256 `GamepadUdpCodec`, bounded length-prefixed JSON IPC framing).
- **`EtherBus.Service`** (`net10.0`): Cross-platform `.NET 10 LTS` daemon supporting:
  - **Windows Service** (`EtherBusService`, Session 0, hardened `NamedPipeServerStreamAcl` on `\\.\pipe\EtherBus.Control.v1`, Win32 `PowerRegisterSuspendResumeNotification`).
  - **Persistent Virtual Gamepad Slots**: Always-mounted OS virtual controllers via **HIDMaestro** (Windows UMDF2 user-mode, MIT) and **`/dev/uinput`** (Linux), driven over authenticated **UDP `3245`** (128-bit truncated HMAC-SHA256, verified up to 1,000 Hz with 0.00% loss across simultaneous co-op controllers).
  - **Linux `systemd` Service** (`AddSystemd()`, Unix Domain Socket `/run/etherbus/control.sock`, native `usbip`, `/dev/uinput`).
  - **Ephemeral Sidecar Mode** (`--ephemeral --parent-pid <pid>`) for portable non-service desktop execution without duplicating backend code.
- **Windows Fluent UI** (`net10.0-windows10.0.19041.0`, `asInvoker`, `WPF-UI 4.3.0`): Non-elevated Windows 11 Fluent desktop client (`Devices`, `Gamepads`, `Settings`).
- **Android TV Server** (Kotlin / Jetpack Compose): 10-foot TV UI with Left `NavigationRail`, authoritative PC-leased **Persistent Virtual Gamepads** view (`UsbGamepadStreamManager` + `GamepadLeaseReducer`), NN/g Progressive Disclosure, and fail-closed Adopted Storage protection.

## Development (`dev.ps1`)

```powershell
.\dev.ps1 doctor            # Verify portable toolchain (.NET 10, JDK 21, Android SDK, adb, scrcpy)
.\dev.ps1 test-all          # Run all Windows (.NET 10 xUnit) and Android (JVM) unit tests
.\dev.ps1 win-publish       # Build optimized ReadyToRun Windows release + portable ZIP
.\dev.ps1 android-publish   # Build R8-minified Android Release APK
.\dev.ps1 linux-docker-test # Build and smoke-test EtherBus.Service in Linux Docker
.\dev.ps1 adb-deploy        # Deploy APK to NVIDIA Shield TV
.\dev.ps1 shield-mirror     # Mirror Shield TV via scrcpy
```

## SpecKit Specifications

Engineering constitution and feature specifications live under `.specify\memory\constitution.md` and `specs\` (`001-persistent-gamepad-slots` complete; `002-symmetric-node-headless-hub` backlog seed).

## License & Attribution

Licensed under **GNU GPL v3.0** (see `LICENSE`).

- **Upstream Origin**: Hard fork and architectural continuation of [`USBAnywhere`](https://github.com/oscarlosu-lab/USBAnywhere) and [`USBAnywhere-Android`](https://github.com/oscarlosu-lab/USBAnywhere-Android) by SnakeFoxu (`oscarlosu-lab`), originally licensed under GNU GPL v3.0.
- **Third-Party Open-Source Components**:
  - **HIDMaestro** (MIT License): User-mode UMDF2 virtual gamepad driver for Windows.
  - **usbip-win2** (`vadimgrn/usbip-win2`, GNU GPL v3.0): Windows UDE/VHCI USB/IP client driver.
  - **WPF-UI** (MIT License): Windows 11 Fluent UI controls for `EtherBus.UI`.
