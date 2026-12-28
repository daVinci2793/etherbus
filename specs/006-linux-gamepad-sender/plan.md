# Implementation Plan: Linux Headless Gamepad Sender

**Branch**: `006-linux-gamepad-sender` | **Date**: 2026-12-18 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/006-linux-gamepad-sender/spec.md`

---

## Summary

Stream USB and Bluetooth controllers from a Linux hub (x64 or Raspberry Pi `arm64`) to the same Windows and Linux receivers that accept Android TV input. The .NET 10 sender reads `evdev` without adding a C/C++ build step. It uses [Spec 001's protocol](../001-persistent-gamepad-slots/contracts/ipc-and-udp-protocol.md) on UDP 3245: 56-byte `EBGP` input frames and 36-byte `EBRB` rumble frames, both authenticated.

`LinuxEvdevEnumerator` discovers controllers, `LinuxEvdevGamepadMapper` translates their reports, and `LinuxEvdevGamepadSenderWorker` streams them under a lease managed by `GamepadLeaseEngine`. `HubControlPlaneServer` exposes `SET_GAMEPAD_SLOTS`, `LIST.gamepads`, and `METRICS` to `GamepadSlotWorker` and `EtherBus.UI`. `HubHostWorker` keeps `usbip-host` and the gamepad sender from claiming the same device.

---

## Technical Context

- **Language / Runtime**: C# 13 / .NET 10 LTS (`EtherBus.Core`, `EtherBus.Service`, `EtherBus.UI`, `EtherBus.Tests`), `TreatWarningsAsErrors=true`, pure managed `LibraryImport` P/Invoke to `libc` (`open`/`close`/`read`/`write`/`ioctl`/`poll`) on Linux.
- **Primary Dependencies**: None added (reuses existing `System.Net.Sockets`, `System.Security.Cryptography.HMACSHA256`, `GamepadUdpCodec`, `LinuxUsbUeventMonitor`, `OpenTelemetry` telemetry hooks).
- **Storage**: In-memory only for gamepad leases and ephemeral 32-byte HMAC session keys (strictly never written to disk per FR-003).
- **Testing**: xUnit portable unit tests (Windows + Linux Docker), Hyper-V Debian 13 `systemd` VM tests, and live Raspberry Pi 4B (`arm64`) -> Windows 11 HIL with physical 8BitDo / Bluetooth controllers.
- **Target Platforms**: Linux `x64` and `arm64` (Debian 12/13, Raspberry Pi OS `rpt-rpi-v8`), interoperating with Windows 11 (`HIDMaestroBackend`) and Linux (`LinuxUinputBackend`) receivers.
- **Performance Goals**: `< 10 ms` p95 LAN input latency, `>= 250 Hz` sustained per controller across 4 concurrent slots, `< 25 ms` rumble actuation, `<= 1 s` vibration stop guarantee.
- **Constraints**: Zero `/dev/uinput` or `/vhci_hcd.` loopback on symmetric `role: both` nodes; mutual exclusion with `usbip-host`; RFC 5737 test privacy.

---

## Constitution Check

| Article | Compliance | Notes |
| --- | --- | --- |
| **Art. I: Functional Core, Imperative Shell** | PASS | `GamepadLeaseEngine`, `LinuxEvdevGamepadMapper`, `EvdevCapabilityClassifier`, and `GamepadLeaseModels` live in pure, side-effect-free `EtherBus.Core` returning explicit `Result<T>` values and immutable snapshots. |
| **Art. II: Least-Privilege Service (.NET 10)** | PASS | Runs inside existing `EtherBus.Service` (`systemd` `Type=notify`); no new ports opened (reuses TLS `3246` and ephemeral outbound UDP socket to receiver's `3245`); zero keys written to disk; zero keys exposed via IPC/logs. |
| **Art. III: Safe Defaults & Fail-Closed** | PASS | Identical serial-less controllers fail closed (`Ambiguous`); multi-PC lease contention fails closed (`LEASE_BUSY`); locally created `uinput` and `vhci_hcd` devices strictly excluded; `usbip-host` active sessions never disrupted. |
| **Art. IV: Human-Centered UX/UI** | PASS | The Windows Gamepads tab lists controllers from `LIST.gamepads` and identifies each connection as USB or Bluetooth. |
| **Art. V: Deterministic DevX & Verification** | PASS | Verified via `dotnet test`, `dev.ps1 style-check`, `dev.ps1 linux-docker-test`, Hyper-V Debian 13 VM, and live Raspberry Pi 4B -> Windows 11 HIL. |

---

## Project Structure

### Documentation (this feature)
```text
specs/006-linux-gamepad-sender/
├── spec.md
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── checklists/
│   └── requirements.md
├── contracts/
│   └── evdev-sender-and-control-contract.md
└── tasks.md
```

### Source Code Changes
```text
windows/src/EtherBus.Core/
├── GamepadLeaseModels.cs          # NEW: PhysicalGamepadDescriptor, GamepadLeaseSnapshot, summaries, enums
├── GamepadLeaseEngine.cs          # NEW: Pure lease reducer (apply/renew/expire/revoke/match/ambiguity)
├── LinuxEvdevGamepadMapper.cs     # NEW: Pure evdev capability classifier, axis calibration, SYN_REPORT state mapper
├── HubControlModels.cs            # EDIT: Add optional Gamepads[] / GamepadLease summary fields to HubStatusSnapshot & RemoteHostMetricsSummary
└── Models.cs                      # EDIT: Add optional DiscoveredGamepad list to DiscoveredHost

windows/src/EtherBus.Service/
├── Hub/
│   ├── ILinuxEvdevEnumerator.cs           # NEW: Testable abstraction over /dev/input/event* + sysfs
│   ├── LinuxEvdevEnumerator.cs            # NEW: Real Linux evdev ioctl + sysfs anti-loopback enumerator
│   ├── ILinuxEvdevStreamAdapter.cs        # NEW: Testable evdev fd reader + EVIOCSFF/EV_FF rumble writer
│   ├── LinuxEvdevStreamAdapter.cs         # NEW: Pure managed LibraryImport evdev reader & FF_RUMBLE actuator
│   ├── LinuxEvdevGamepadSenderWorker.cs   # NEW: Lease lifecycle, hotplug, per-slot UDP 3245 sender & rumble loop, IGamepadLeaseCoordinator
│   ├── HubControlPlaneServer.cs           # EDIT: Handle AUTH SET_GAMEPAD_SLOTS, emit LIST.gamepads, revoke lease on UNPAIR
│   ├── HubHostWorker.cs                   # EDIT: Respect IGamepadLeaseCoordinator mutual exclusion, revoke lease on peer revoke, expose status/metrics
│   └── LinuxUsbUeventMonitor.cs           # EDIT: Also trigger reconcile on SUBSYSTEM=input add/remove events
├── UsbIpBackend.cs                        # EDIT: Parse optional LIST.gamepads[] into DiscoveredHost
├── ControlCommandLine.cs                  # EDIT: Display detected gamepads & lease state in `etherbus-cli status`
├── Observability/EtherBusLog.cs           # EDIT: Structured high-perf log events for gamepad lease/stream/rumble
└── Program.cs                             # EDIT: Register LinuxEvdevEnumerator & LinuxEvdevGamepadSenderWorker on Linux

windows/src/EtherBus.UI/
└── MainWindow.Gamepads.cs                 # EDIT: Include DiscoveredHost.Gamepads (USB + Bluetooth) in slot controller picker

windows/tests/EtherBus.Tests/
├── GamepadLeaseEngineTests.cs             # NEW: Exhaustive unit tests for lease lifecycle, multi-PC BUSY, serial matching, ambiguity
├── LinuxEvdevGamepadMapperTests.cs        # NEW: Unit tests for Xbox/8BitDo/DualSense/Switch Pro mapping, axis calibration, Y-invert, anti-loopback
└── LinuxEvdevSenderIntegrationTests.cs    # NEW: End-to-end TLS 3246 SET_GAMEPAD_SLOTS -> UDP 3245 EBGP/EBRB -> rumble + revoke + usbip-host yield tests
```

---

## Post-Design Constitution Re-Check

All five Constitution Articles still pass after design:
- Pure functional core (`GamepadLeaseEngine`, `LinuxEvdevGamepadMapper`) has zero OS/IO dependencies and runs identically on Windows and Linux xUnit.
- Imperative shell (`LinuxEvdevEnumerator`, `LinuxEvdevStreamAdapter`, `LinuxEvdevGamepadSenderWorker`) uses `SafeHandle`, bounded non-blocking `poll()`, explicit `Result<T>`, and a `finally` block that stops rumble and runs `EVIOCRMFF` cleanup.
- No sensitive data or session keys ever touch disk, logs, or IPC snapshots.
