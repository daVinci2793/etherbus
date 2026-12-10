# Implementation Plan: Persistent Virtual Gamepad Slots

**Branch**: `001-persistent-gamepad-slots` | **Date**: 2026-12-09 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/001-persistent-gamepad-slots/spec.md`

## Summary

Add opt-in Persistent Virtual Gamepad Slots (0 to 4 slots) to `EtherBus` so configured virtual controllers remain continuously mounted while `EtherBus.Service` runs, eliminating player-slot reshuffling across physical controller sleep/wake cycles. Pure slot routing, authenticated binary UDP framing, and dead-man neutralization live in `EtherBus.Core` (`net10.0`), while thin OS-native adapters implement `IVirtualGamepadBackend` (`HIDMaestro` UMDF2 on Windows, native `/dev/uinput` on Linux, optional detect-only `ViGEmBus` fallback), fed by raw USB capture from the Android foreground service.

## Technical Context

- **Language/Version**: C# 14 / .NET 10 LTS (`net10.0`, `net10.0-windows10.0.19041.0`), Kotlin 2.x (Android API 26..36)
- **Primary Dependencies**: `EtherBus.Core` (zero external runtime deps), `EtherBus.Service` (`Microsoft.Extensions.Hosting.WindowsServices`, `Microsoft.Extensions.Hosting.Systemd`), `HIDMaestro` UMDF2 shared-memory interface (Windows), native Linux `/dev/uinput` `ioctl` (Linux), `WPF-UI 4.3.0` (`EtherBus.UI`)
- **Storage**: Atomic JSON persistence (`%ProgramData%\EtherBus\state.json` on Windows, `/etc/etherbus/state.json` on Linux, `EncryptedSharedPreferences` on Android for paired 256-bit UDP key)
- **Testing**: xUnit (`EtherBus.Tests`, `TreatWarningsAsErrors=true`) + Android JVM unit tests (`./gradlew testDebugUnitTest`) + Linux Docker smoke test (`./dev.ps1 linux-docker-test`)
- **Target Platform**: Windows 11 (x64/ARM64), Linux (`systemd` x64/ARM64), Android TV (NVIDIA Shield / API 26+)
- **Performance Goals**: < 2 ms LAN UDP frame processing, 100 ms idle heartbeats, < 600 ms dead-man neutralization on disconnect, <= 30 Hz rate-limited rumble
- **Constraints**: 100% FOSS (GNU GPL v3.0, zero paid virtual HID drivers), non-elevated desktop UI (`asInvoker`), zero `USB_DEVICE_ATTACHED` contention with Moonlight, no unauthenticated UDP input injection
- **Scale/Scope**: 0 to 4 persistent virtual gamepad slots per host; coexists cleanly with generic USB/IP for non-gamepad peripherals

## Constitution Check

*Pre-Design & Post-Design Gate Evaluation against `.specify/memory/constitution.md`:*

- [x] **Article I (Functional Core, Imperative Shell)**: `GamepadSlotRouter`, `GamepadUdpCodec` (HMAC-SHA256 + replay window), `GamepadInputState`, and `IVirtualGamepadBackend` live purely in `EtherBus.Core` with `Result<T>` error handling and zero OS/UI side effects.
- [x] **Article II (Cross-Platform Least-Privilege Service)**: Virtual slot lifecycle runs strictly inside `EtherBus.Service` (Windows Session 0 / Linux `systemd`); `EtherBus.UI` remains 100% non-elevated (`asInvoker`) communicating only over hardened local IPC.
- [x] **Article III (Safe Defaults & Fail-Closed Policies)**: Feature is opt-in (default `slotCount = 0`), excludes bound controllers from raw USB/IP export to prevent double-input, rejects unauthenticated/replayed UDP frames, and neutralizes inputs/rumble on disconnect.
- [x] **Article IV (Human-Centered UX/UI)**: Clean `Gamepads` section in `EtherBus.UI` with custom slot labels, live status badges (`Idle`, `Active`, `Disconnected`, `Conflict`), and zero developer jargon.
- [x] **Article V (Deterministic DevX & Verification)**: Full unit coverage via `NullVirtualGamepadBackend` in `EtherBus.Tests` (`TreatWarningsAsErrors=true`) plus live validation steps in `quickstart.md`.

## Project Structure

### Documentation (this feature)

```text
specs/001-persistent-gamepad-slots/
├── spec.md                              # Technology-agnostic user stories & requirements
├── plan.md                              # This implementation plan
├── research.md                          # 5-way 2026 virtual gamepad driver trade study
├── data-model.md                        # Immutable domain records & state transitions
├── quickstart.md                        # End-to-end validation guide
├── checklists/
│   └── requirements.md                  # Spec quality validation checklist
└── contracts/
    └── ipc-and-udp-protocol.md          # IVirtualGamepadBackend, IPC & UDP wire format
```

### Source Code (repository root)

```text
windows/
├── src/
│   ├── EtherBus.Core/
│   │   ├── GamepadModels.cs             # Immutable slot/input/rumble records
│   │   ├── GamepadSlotRouter.cs         # Pure slot state machine & dead-man logic
│   │   ├── GamepadUdpCodec.cs           # Authenticated 56B/36B binary UDP codec
│   │   └── IVirtualGamepadBackend.cs    # Pluggable OS backend interface
│   ├── EtherBus.Service/
│   │   ├── Gamepads/
│   │   │   ├── GamepadSlotWorker.cs     # Hosted UDP listener + dead-man ticker
│   │   │   ├── HidMaestroBackend.cs     # Windows UMDF2 primary adapter
│   │   │   ├── LinuxUinputBackend.cs    # Linux /dev/uinput adapter
│   │   │   └── ViGEmCompatBackend.cs    # Optional detect-only fallback
│   │   └── NamedPipeIpcServer.cs        # GetGamepadSlots / ConfigureGamepadSlots IPC
│   └── EtherBus.UI/
│       └── MainWindow.xaml(.cs)         # Gamepads view (slot count, labels, bindings, conflicts)
└── tests/
    └── EtherBus.Tests/
        └── GamepadSlotTests.cs          # Pure router, codec, HMAC, replay, dead-man tests

android/
└── app/src/main/java/com/usbanywhere/
    └── server/
        └── GamepadUdpBridge.kt          # Raw USB XInput interrupt-IN/OUT <-> authenticated UDP
```
