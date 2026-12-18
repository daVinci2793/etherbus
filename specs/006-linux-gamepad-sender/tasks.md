# Tasks: Spec 006 Linux Headless Gamepad Sender

**Input**: Design documents from `specs/006-linux-gamepad-sender/` (`spec.md`, `plan.md`, `research.md`, `data-model.md`, `contracts/evdev-sender-and-control-contract.md`, `quickstart.md`)

---

## Phase 1: Functional Core (`EtherBus.Core`)

- [x] **T001** Create `windows/src/EtherBus.Core/GamepadLeaseModels.cs` with `EvdevAxisCalibration`, `PhysicalGamepadTransport`, `PhysicalGamepadDescriptor`, `GamepadSlotBindingSpec`, `GamepadLeaseStatus`, `GamepadSlotStreamState`, `GamepadSlotLeaseSummary`, `GamepadLeaseSnapshot`, `GamepadLeasePublicStatus`, `PhysicalGamepadSummary`, and `RemoteGamepadDevice`.
- [x] **T002** Create `windows/src/EtherBus.Core/GamepadLeaseEngine.cs` implementing pure `ApplyLease`, `TickExpiry`, `RevokeOwner`, `ParseSetGamepadSlotsPayload`, and `MatchControllers` (serial-first exact match, unique hardware-ID match, fail-closed `Ambiguous`, multi-PC `LEASE_BUSY`).
- [x] **T003** Create `windows/src/EtherBus.Core/LinuxEvdevGamepadMapper.cs` implementing pure `EvdevCapabilityClassifier` (digital-only + analog gamepads, anti-loopback `/sys/devices/virtual/input/`, `/vhci_hcd.`, `BUS_VIRTUAL`, and verified BlueZ-only UHID provenance) and `LinuxEvdevGamepadMapper` (Xbox/8BitDo/DualSense/Switch Pro buttons, `ABS_Z`/`ABS_RZ`/`ABS_BRAKE`/`ABS_GAS`/`ABS_HAT2*` triggers, `ABS_X`/`ABS_Y`/`ABS_RX`/`ABS_RY` with Y-axis inversion, hat + digital D-pad, `EVIOCGKEY`/`EVIOCGABS` sync, and `SYN_DROPPED` recovery).
- [x] **T004** Update `windows/src/EtherBus.Core/HubControlModels.cs`, `windows/src/EtherBus.Core/Models.cs`, and `windows/src/EtherBus.Core/GamepadSlotEditor.cs` to add additive `Gamepads` / `GamepadLease` summaries, `DiscoveredHost.Gamepads`, and serial-preserving device picker entries (`BoundSerial` propagation).

## Phase 2: Linux `evdev` Adapter & Sender Worker (`EtherBus.Service`)

- [x] **T005** Create `windows/src/EtherBus.Service/Hub/ILinuxEvdevEnumerator.cs` and `LinuxEvdevEnumerator.cs` (pure managed `LibraryImport` `EVIOCGID`, `EVIOCGNAME`, `EVIOCGUNIQ`, `EVIOCGBIT`, `EVIOCGABS`, sysfs realpath + USB busId/serial resolution, anti-loopback filtering).
- [x] **T006** Create `windows/src/EtherBus.Service/Hub/ILinuxEvdevStreamAdapter.cs` and `LinuxEvdevStreamAdapter.cs` (non-blocking `open`/`poll`/`read` with `SafeHandle`, `EVIOCGKEY`/`EVIOCGABS` initial & `SYN_DROPPED` resync, single reusable `EVIOCSFF` `replay.length = 0` + `EV_FF` rumble play/stop + `EVIOCRMFF` cleanup).
- [x] **T007** Create `windows/src/EtherBus.Service/Hub/LinuxEvdevGamepadSenderWorker.cs` implementing `IGamepadLeaseCoordinator`, serialized credential-revalidated lease mutations, monotonic lease expiry, `SUBSYSTEM=input` hotplug + fallback rescan, per-slot UDP 3245 `EBGP` input/heartbeat/disconnect streaming with epoch rollover guard, and inbound `EBRB` rumble dispatch.

## Phase 3: Control Plane, Hub Coexistence, Client Discovery & CLI

- [x] **T008** Update `windows/src/EtherBus.Service/Hub/HubControlPlaneServer.cs` to handle authenticated `SET_GAMEPAD_SLOTS <json>`, emit additive `LIST.gamepads`, expose gamepad sender metrics in `METRICS`, and revoke leases atomically on `UNPAIR`.
- [x] **T009** Update `windows/src/EtherBus.Service/Hub/HubHostWorker.cs`, `LinuxUsbUeventMonitor.cs`, `Observability/EtherBusLog.cs`, and `Program.cs` to enforce atomic `Active`/`Attaching` <-> gamepad lease mutual exclusion, revoke leases on admin `peers revoke`, trigger reconcile on `SUBSYSTEM=input`, and register the sender worker on Linux.
- [x] **T010** Update `windows/src/EtherBus.Service/UsbIpBackend.cs`, `RemoteControlClient.cs` (preserve `LEASE_BUSY`), `ControlCommandLine.cs` (`etherbus-cli status` gamepad/lease display), and `windows/src/EtherBus.UI/MainWindow.Gamepads.cs` (surface `DiscoveredHost.Gamepads` with USB/Bluetooth badge + `BoundSerial` selection).

## Phase 4: Tests, Adversarial Review & Live Hardware-in-the-Loop Verification

- [x] **T011** Add comprehensive unit & integration tests: `GamepadLeaseEngineTests.cs`, `LinuxEvdevGamepadMapperTests.cs`, and `LinuxEvdevSenderIntegrationTests.cs` (TLS 3246 `SET_GAMEPAD_SLOTS` -> UDP 3245 `EBGP`/`EBRB` + `LEASE_BUSY` + `UNPAIR` revocation + `usbip-host` yield + `SYN_DROPPED` + anti-loopback).
- [x] **T012** Run full verification: `dotnet test -c Release`, `dev.ps1 style-check`, `dev.ps1 linux-docker-test`, adversarial `code-review`, Debian 13 Hyper-V VM anti-loopback + loopback verification, and live **Raspberry Pi 4B -> Windows 11** HIL with real 8BitDo / Bluetooth controller & rumble!
