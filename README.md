# EtherBus

**Open-Source USB over IP for Windows, Linux, and Android TV.**

EtherBus is a functional-first, least-privilege architectural continuation and hard fork of [`oscarlosu-lab/USBAnywhere`](https://github.com/oscarlosu-lab/USBAnywhere) and [`oscarlosu-lab/USBAnywhere-Android`](https://github.com/oscarlosu-lab/USBAnywhere-Android), licensed under **GNU GPL v3.0**.

## Architecture

- **`EtherBus.Core`** (`net10.0`): Pure functional domain core (`Result<T>`, immutable `ServiceSnapshot`, fail-closed `HardwareId` favorite resolution, deterministic VHCI sleep/stream reconciliation, bounded length-prefixed JSON IPC framing).
- **`EtherBus.Service`** (`net10.0`): Cross-platform `.NET 10 LTS` daemon supporting:
  - **Windows Service** (`EtherBusService`, Session 0, hardened `NamedPipeServerStreamAcl` on `\\.\pipe\EtherBus.Control.v1`, Win32 `PowerRegisterSuspendResumeNotification`).
  - **Linux `systemd` Service** (`AddSystemd()`, Unix Domain Socket `/run/etherbus/control.sock`, native `usbip`).
  - **Ephemeral Sidecar Mode** (`--ephemeral --parent-pid <pid>`) for portable non-service desktop execution without duplicating backend code.
- **Windows Fluent UI** (`net10.0-windows10.0.19041.0`, `asInvoker`, `WPF-UI 4.3.0`): Non-elevated Windows 11 Fluent desktop client.
- **Android TV Server** (Kotlin / Jetpack Compose): 10-foot TV UI with Left `NavigationRail`, NN/g Progressive Disclosure, and fail-closed Adopted Storage protection.

## Development (`dev.ps1`)

```powershell
.\dev.ps1 doctor         # Verify portable toolchain (.NET 10, JDK 21, Android SDK, adb, scrcpy)
.\dev.ps1 test-all       # Run all Windows (.NET 10 xUnit) and Android (JVM) unit tests
.\dev.ps1 win-build      # Build EtherBus.slnx in Release
.\dev.ps1 android-build  # Build Android Debug APK
.\dev.ps1 adb-deploy     # Deploy APK to NVIDIA Shield TV
.\dev.ps1 shield-mirror  # Mirror Shield TV via scrcpy
```

## SpecKit Constitution

Engineering invariants and architecture specs live under `.specify\memory\constitution.md` and `.specify\specs\`.

## License & Attribution

Licensed under **GNU GPL v3.0**. Derived from `USBAnywhere` and `USBAnywhere-Android` by SnakeFoxu (`oscarlosu-lab`).
