---
description: "Actionable, dependency-ordered task list for 001-persistent-gamepad-slots"
---

# Tasks: Persistent Virtual Gamepad Slots

**Input**: Design documents from `specs/001-persistent-gamepad-slots/`
**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/ipc-and-udp-protocol.md`, `quickstart.md`

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (different files, no dependencies on incomplete tasks)
- **[Story]**: User story label (`[US1]`, `[US2]`, `[US3]`) required for user story phase tasks only

---

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Create module folders and test scaffolding without changing existing generic USB/IP behavior

- [x] T001 Create `windows/src/EtherBus.Service/Gamepads/` directory for OS-native virtual gamepad adapters
- [x] T002 [P] Create `windows/tests/EtherBus.Tests/GamepadSlotTests.cs` test fixture stub

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Pure functional core models, backend abstraction, authenticated UDP codec, and state persistence schema that all user stories depend on

- [x] T003 [P] Define immutable `VirtualGamepadProfile`, `GamepadSlotState`, `GamepadSlotConfig` (enforcing `data-model.md` `GamepadSlotConfig.SlotIndex`, `GamepadSlotConfig.Label`, `GamepadSlotConfig.BoundHardwareId`, and `GamepadSlotConfig.DeadManTimeoutMs`), `GamepadSlotStatus`, `GamepadInputState`, and `GamepadRumbleState` records in `windows/src/EtherBus.Core/GamepadModels.cs`
- [x] T004 [P] Define `IVirtualGamepadBackend` interface and `NullVirtualGamepadBackend` test double per `contracts/ipc-and-udp-protocol.md` in `windows/src/EtherBus.Core/IVirtualGamepadBackend.cs`
- [x] T005 [P] Implement authenticated 56-byte input / 36-byte rumble binary UDP codec (HMAC-SHA256 tag verification, session epoch, and monotonic sequence window) in `windows/src/EtherBus.Core/GamepadUdpCodec.cs`
- [x] T006 Implement pure functional `GamepadSlotRouter` (slot validation, duplicate `(BoundHostIp, BoundHardwareId, BoundSerial)` rejection per `data-model.md` Validation Rules, state transitions, and dead-man timeout evaluation) in `windows/src/EtherBus.Core/GamepadSlotRouter.cs`
- [x] T007 Exclude controllers bound to persistent slots from raw USB/IP auto-attach in `windows/src/EtherBus.Core/DeviceLifecycleEngine.cs`
- [x] T008 Extend `ServiceConfig` and `ServiceSnapshot` to persist `GamepadSlots` atomically via `ServiceStateStore` in `windows/src/EtherBus.Core/DomainModels.cs` and `windows/src/EtherBus.Service/ServiceStateStore.cs`
- [x] T009 [P] Add pure unit tests covering `GamepadSlotRouter`, `GamepadUdpCodec` (valid HMAC, tampered tag rejection, replay/out-of-order rejection), and `DeviceLifecycleEngine` raw USB/IP exclusion in `windows/tests/EtherBus.Tests/GamepadSlotTests.cs`

**Checkpoint**: `.\dev.ps1 win-test` passes with all pure functional core, codec, and router invariants verified.

---

## Phase 3: User Story 1 - Stable Player Slot Ownership Across Sleep and Wake (Priority: P1) MVP

**Goal**: Keep configured virtual gamepad slots continuously mounted at service startup and allow remote controllers to seamlessly resume driving their assigned slot across sleep/wake cycles.

**Independent Test**: Configure 2 slots, keep physical controllers asleep, confirm both slots appear in OS controller panel, wake controllers in reverse order, power off Player 1 for 10 seconds and power back on, and verify Player 1 resumes on the exact same slot with zero hotplug events.

### Implementation for User Story 1

- [x] T010 [P] [US1] Implement `HidMaestroBackend` (Windows UMDF2 shared-memory adapter with startup availability probe and XInput slot verification) in `windows/src/EtherBus.Service/Gamepads/HidMaestroBackend.cs`
- [x] T011 [P] [US1] Implement `LinuxUinputBackend` (pure C# `/dev/uinput` `BUS_USB` `045e:028e` virtual pad adapter with self-capture exclusion) in `windows/src/EtherBus.Service/Gamepads/LinuxUinputBackend.cs`
- [x] T012 [US1] Decide optional ViGEm support: retain HIDMaestro as the Windows backend; remove the unreferenced detect-only ViGEm stub because it provides no mounting fallback.
- [x] T013 [US1] Implement `GamepadSlotWorker` hosted `BackgroundService` (mounts configured slots on startup, listens on authenticated UDP port `3245`, feeds decoded `GamepadInputState` to `IVirtualGamepadBackend`) in `windows/src/EtherBus.Service/Gamepads/GamepadSlotWorker.cs`
- [x] T014 [US1] Register OS-appropriate `IVirtualGamepadBackend` and `GamepadSlotWorker` in `windows/src/EtherBus.Service/Program.cs`
- [x] T015 [US1] Implement Android `GamepadUdpBridge.kt` (raw USB XInput interrupt-IN reader inside `UsbIpServerService`, 100 ms idle full-state heartbeat, HMAC-SHA256 signing, and exclusion of slot-bound devices from `OP_REQ_DEVLIST`) in `android/app/src/main/java/com/usbanywhere/server/GamepadUdpBridge.kt`

**Checkpoint**: User Story 1 is independently functional end-to-end (MVP).

---

## Phase 4: User Story 2 - Deterministic Slot Assignment & Custom Naming (Priority: P2)

**Goal**: Let users configure 0 to 4 persistent slots, custom labels, target profiles, and physical controller bindings in `EtherBus.UI`, with visible OS slot conflict warnings and identical-model ambiguity detection.

**Independent Test**: Configure 2 slots with custom labels and bindings in `EtherBus.UI`, restart `EtherBusService`, and confirm all slot configs, labels, and bindings restore cleanly (and verify conflict warning when an external controller occupies XInput 0).

### Implementation for User Story 2

- [x] T016 [US2] Add `GetGamepadSlots`, `ConfigureGamepadSlots`, and `NeutralizeSlot` IPC command constants and payload records per `contracts/ipc-and-udp-protocol.md` in `windows/src/EtherBus.Core/IpcProtocol.cs`
- [x] T017 [US2] Handle `GetGamepadSlots`, `ConfigureGamepadSlots`, and `NeutralizeSlot` in `windows/src/EtherBus.Service/NamedPipeIpcServer.cs`
- [x] T018 [US2] Add `GetGamepadSlotsAsync`, `ConfigureGamepadSlotsAsync`, and `NeutralizeSlotAsync` client methods in `windows/src/EtherBus.UI/EtherBusIpcClient.cs`
- [x] T019 [US2] Add Fluent `Gamepads` navigation tab (slot count selector 0..4, custom label editor, profile picker, physical controller binding dropdown, ambiguity warning, and OS slot conflict banner) in `windows/src/EtherBus.UI/MainWindow.xaml` and `windows/src/EtherBus.UI/MainWindow.xaml.cs`

**Checkpoint**: User Stories 1 and 2 are both independently functional and configurable without editing JSON files.

---

## Phase 5: User Story 3 - Force Feedback (Rumble) & Safe Disconnect Neutralization (Priority: P3)

**Goal**: Route in-game rumble feedback to the authenticated physical owner of each slot and guarantee rapid input/motor neutralization on unexpected disconnect.

**Independent Test**: Hold an analog stick at full deflection with active rumble, sever network connectivity, and verify all axes, buttons, and vibration motors return to neutral within 600 ms and UI reflects `Disconnected`.

### Implementation for User Story 3

- [x] T020 [US3] Implement dead-man neutralizer ticker (configurable `GamepadSlotConfig.DeadManTimeoutMs` per `data-model.md`, default 500 ms, immediate neutralize on explicit `Disconnect` frame) in `windows/src/EtherBus.Service/Gamepads/GamepadSlotWorker.cs`
- [x] T021 [US3] Wire reverse authenticated 36-byte rumble forwarding (`IVirtualGamepadBackend.RumbleReceived` -> 30 Hz rate-limiter -> zero-motor shutoff on disconnect/timeout) in `windows/src/EtherBus.Service/Gamepads/GamepadSlotWorker.cs`
- [x] T022 [P] [US3] Implement Linux `EV_FF` effect upload/erase/playback handling in `windows/src/EtherBus.Service/Gamepads/LinuxUinputBackend.cs` backed by pure `UinputForceFeedbackState` in `EtherBus.Core` (Clang-verified 64-bit `x86_64`/`aarch64` Linux UAPI structs and ioctls).
- [x] T023 [P] [US3] Receive authenticated rumble frames and write 8-byte XInput interrupt-OUT rumble packets (with automatic motor-zero expiry) in `android/app/src/main/java/com/usbanywhere/server/GamepadUdpBridge.kt`
- [x] T024 [P] [US3] Add dead-man timeout neutralization and rumble rate-limit / disconnect shutoff unit tests in `windows/tests/EtherBus.Tests/GamepadSlotTests.cs`

**Checkpoint**: Source implementation and local regressions cover persistent slots and Windows rumble. Linux rumble remains deferred; physical acceptance is recorded separately.

---

## Phase 6: Polish & Cross-Cutting Concerns

**Purpose**: Documentation, cross-platform Docker verification, and end-to-end validation

- [x] T025 [P] Update `docs/ARCHITECTURE.md` and `docs/SECURITY-MODEL.md` with Persistent Virtual Gamepad Slots, UDP port `3245` HMAC authentication, and Sunshine/Moonlight coexistence notes
- [x] T026 Run applicable local validation (`.\dev.ps1 test-all`, `.\dev.ps1 win-build`, `.\dev.ps1 linux-docker-test`).
- [ ] T027 Run the current paired-control build through `quickstart.md` on authorized Windows/Linux/Android hardware, including sleep/wake and physical rumble acceptance. (Windows 11 + physical NVIDIA Shield 2-player 3.5+ hour session with sleep/wake and rumble passed on v2.0.0, and Debian 12 `/dev/uinput` creation passed; full Linux-to-Shield paired streaming remains open, and Linux `EV_FF` rumble remains deferred in T022.)

---

## Dependencies & Execution Order

- **Phase 1 (Setup)** -> **Phase 2 (Foundational, T003–T009)**: Blocks all user stories.
- **Phase 3 (US1, T010–T015)**: Depends on Phase 2. Delivers MVP.
- **Phase 4 (US2, T016–T019)**: Depends on Phase 2 (and integrates with US1's `GamepadSlotWorker`).
- **Phase 5 (US3, T020–T024)**: Depends on Phase 3 (`GamepadSlotWorker` + `GamepadUdpBridge.kt`).
- **Phase 6 (Polish, T025–T026)**: Depends on Phases 3–5.

### Parallel Opportunities

- **Phase 2**: T003, T004, T005 can run in parallel.
- **Phase 3 (US1)**: T010 (`HidMaestroBackend`), T011 (`LinuxUinputBackend`), and T015 (`GamepadUdpBridge.kt`) touch separate files and can run in parallel.
- **Phase 5 (US3)**: T022 (Linux `EV_FF`), T023 (Android rumble OUT), and T024 (unit tests) can run in parallel.

### Suggested MVP Scope

Complete **Phases 1–3 (T001–T015)** first to validate persistent Player 1 / Player 2 slot ownership across real 8BitDo sleep/wake cycles before building the UI configuration tab (Phase 4) and rumble/dead-man polish (Phase 5).
