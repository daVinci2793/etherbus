# EtherBus Architecture

## Design Overview

EtherBus separates **pure domain logic**, **privileged OS daemon execution**, and **non-elevated user interfaces** across Windows, Linux, and Android TV.

```text
+---------------------------------------------------------------+
|  EtherBus.UI (Windows 11 Fluent, asInvoker, zero UAC)         |
|  - Renders immutable ServiceSnapshot                          |
|  - Sends typed IpcRequest frames                              |
|  - Auto-spawns --ephemeral sidecar if no system service       |
+------------------------------+--------------------------------+
                               | Length-prefixed JSON over
                               | \\.\pipe\EtherBus.Control.v1 (Win)
                               | /run/etherbus/control.sock   (Linux)
+------------------------------v--------------------------------+
|  EtherBus.Service (.NET 10 LTS, net10.0)                      |
|  - Windows Service (Session 0, AddWindowsService)             |
|  - Linux systemd daemon (AddSystemd, Type=notify)             |
|  - Session 0 power callbacks (PowerRegisterSuspendResume)     |
|  - Atomic state persistence (Windows service: protected       |
|    %ProgramData%\EtherBus; portable: per-user %LocalAppData%; |
|    Linux: /var/lib/etherbus or per-user XDG state)             |
|  - Serialized usbip attach/detach/port execution              |
+------------------------------+--------------------------------+
                               |
+------------------------------v--------------------------------+
|  EtherBus.Core (.NET 10, pure functional library)             |
|  - Result<T>, immutable records, ServiceSnapshot              |
|  - DeviceLifecycleEngine: validation, fail-closed HardwareId  |
|    favorite resolution, VHCI reconciliation, usbip port parser|
|  - Bounded IpcFraming (MaxFrameBytes = 256 KB)                |
+---------------------------------------------------------------+
```

## Persistent Virtual Gamepad Slots (`EtherBus.Service.Gamepads`)

- Optional 0–4 persistent virtual slots managed inside `EtherBus.Service` via the pluggable `IVirtualGamepadBackend` interface:
  - **Windows primary**: `HIDMaestro` (MIT, UMDF2 user-mode minidriver), verified against its pinned release hash before loading. Report adapters are compiled when a slot mounts, and rumble output decoding covers all four emulated profiles (`Xbox360` XUSB/HID, `XboxOne` XUSB/BT HID `0x03`, `DualSense` and `SwitchPro` via HIDMaestro `OutputDecoded`).
  - **Linux primary**: Native `/dev/uinput` (`BUS_USB` `045e:028e`, `UI_ABS_SETUP` ranges, D-pad hats, `EV_KEY` buttons, and `EV_FF` `FF_RUMBLE` upload/erase/play handling) in pure `.NET 10` C#.
- **Two-lane peripheral guide**:
  - **Persistent Virtual Gamepad Slots (`UDP 3245`)**: Recommended for wireless couch controllers (8BitDo, Xbox, DualSense, Switch Pro) so sleep/wake cycles never scramble OS player slots.
  - **Raw USB/IP Passthrough (`TCP 3240`)**: Recommended for wired force-feedback steering wheels, HOTAS/flight sticks, pedals, cameras, audio interfaces, and peripherals that rely on native vendor software or DirectInput HID PID 1.0 loops. Android's USB/IP worker and native `usbfs` reaper run at low-latency audio/input priority with `TCP_NODELAY`, `IPTOS_LOWDELAY`, zero-alloc URB reply headers, and cached JNI array classes.
- Coexists cleanly with generic USB/IP (`usbip-win2` / `vhci_hcd`): any controller bound to a persistent slot is automatically excluded from raw USB/IP auto-attach.
- When using Persistent Virtual Gamepad Slots alongside Sunshine/Moonlight, disable Moonlight's built-in USB driver and Sunshine's virtual gamepad creation to prevent duplicate Player 1 input.

## Android TV Server (`android/`)

Mirrors the same **Functional Core, Imperative Shell** architecture as `.NET`:

- **`android:core` (`com.etherbus.core`, pure Kotlin JVM library)**: Zero `android.*` imports on its compile classpath. Contains `CoreResult<T>`, `GamepadLeaseReducer` (idempotent `NOOP_RENEW`, 35s TTL expiry, `FR-010` serial-number disambiguation), `GamepadUdpCodec` (HMAC-SHA256 56-byte input / 36-byte rumble), `XInputReportParser` (20-byte report decoder + stale held-input neutralization predicate), and `UsbStoragePolicy`.
- **`android:app` (application ID `com.etherbus.android`, imperative Android shell)**:
  - **Explicit Dependency Wiring (`AppContainer`)** and structured concurrency (`SupervisorJob` / `lifecycleScope` cancelled cleanly in `onDestroy()`).
  - **Atomic USB Handle Ownership**: `DeviceOwnershipCoordinator` inside `UsbHostManager` coordinates raw USB/IP (`RAW_USBIP`) and persistent gamepad (`GAMEPAD_SLOT`) ownership atomically. Gamepad leases preempt matching raw USB/IP owners, `GamepadStreamOrchestrator` awaits old stream handle release before reconfiguration restarts, and serial-aware share policy re-evaluates identical devices once permission reveals their serial number.
  - **Ordered USB/IP Teardown**: `UrbSession` (backed by `ControlTransferRunner`, `IsochronousTransferCodec`, and `UsbDescriptorHelper`) owns a duplicate descriptor. Shutdown cancels work, waits for control transfers and the reaper, closes the Android connection, then destroys native state. Unlinked control transfers are purged immediately from the 32-slot bounded executor queue. Submit and unlink responses share one serialization gate.
  - **Bounded Network Work**: `ControlPlaneServer` hosts read-only TCP `3241`, paired TLS `3246`, and UDP discovery, sharing 32 client permits, an 8 KiB request limit, and a 2.5-second deadline. Ports `3241` and `3246` are reserved from the USB/IP port setting, explicit bind addresses fail closed without widening to `0.0.0.0`, and TLS listener errors surface in `STATUS` and the TV UI. USB/IP accepts 16 clients, bounds partial frames to 5 seconds, and limits pending data to 8 MiB per session.
  - **Storage Policy**: Each current attachment needs explicit local storage approval. Every listing and acquisition path checks current identity and policy.
  - **Updates**: SHA-256-verified APKs are handed to Android's package installer after local permission is granted; installer handoff and permission failures have distinct UI states.
  - **10-Foot Material 3 TV UI**: Clean 3-tab Left `NavigationRail` (`Server`, `Gamepad`, `Settings`), high-density horizontal device cards, `.tvFocusRing()` on every interactive element, live read-only Persistent Virtual Gamepads telemetry view, and NN/g two-tier Progressive Disclosure on Settings.

## Domain and effect boundaries

Protocol decoding, configuration validation, storage-export authorization and
reconciliation produce values or decisions before an adapter performs I/O.
The Android lease reducer accepts the current snapshot and elapsed time and
returns the next snapshot. The .NET slot router is a small synchronized state
holder with deterministic decisions, rather than an immutable reducer: it owns
at most four slot cursors and receives both elapsed time and UTC observations.
Native handles, socket ownership and persistence stay in service adapters.

On .NET, `IpcTransportListener` owns the Windows Named Pipe and Linux Unix Domain
Socket accept loops (keeping an owned listener open across client saturation and
bounding per-command dispatch), `ServiceSnapshotStore` manages thread-safe
snapshot and normalized slot state, and `NamedPipeIpcServer` routes IPC commands.
`GamepadSlotWorker` groups paired Linux and Android leases by certificate fingerprint and
delegates rate-limited, order-preserving rumble transmission to `RumbleDispatcher`,
which serializes limiter decisions, per-slot test-rumble generation arbitration, UDP sends, and ownership revocation under one
lock. `EtherBus.UI` splits sidecar lifecycle into `SidecarManager` and view logic
into focused partial files (`MainWindow.Devices.cs`, `MainWindow.Gamepads.cs`,
`MainWindow.Diagnostics.cs`, `MainWindow.Settings.cs`, `GamepadTesterPanel.cs`, `TextInputDialog.cs`).

The worker serializes native remounts, incoming frames and neutralization through
one routing semaphore. Slow TLS renewals use a separate configuration semaphore.
This bounds coordination without introducing an actor framework or allocating a
new slot graph for every report.

Desktop polling remains a bounded request/response path. Content versions skip
unchanged visual trees, pending edits retain focus, and expensive probes are
cached. Retain that model for the small local dashboard rather than adding a
long-lived subscription protocol and a wholesale MVVM rewrite in the same
servicing change. WPF event adapters remain `async void` where the event contract
requires it; asynchronous operations return tasks. The existing explicit dark
palette is retained across desktop and Android instead of mixing system-selected
surfaces with hard-coded dark cards.

Elapsed time drives dead-man expiry, packet-rate windows and rumble limits.
Android uses `SystemClock.elapsedRealtime`, including deep sleep; .NET uses
`TimeProvider` timestamps. Suspend behavior depends on the platform clock and
requires the target-machine acceptance described in the audit register.

Source-generated JSON and a repository-wide `LoggerMessage` migration remain
optional optimizations. The packet hot path already uses a fixed binary codec;
JSON serves bounded configuration/IPC traffic and native report writers are
cached. Trimming/AOT is not enabled for the reflection-based HIDMaestro adapter
or WPF. Introduce those generators when profiling or a supported deployment
target gives them a concrete benefit.

The existing xUnit v2 tests remain on the updated test SDK/adapter. An xUnit v3
or Microsoft.Testing.Platform migration is a separate tooling choice rather
than a prerequisite for the current regressions.

## Repository and compatibility boundaries

`windows/` is the historical .NET workspace: Core and Service also target Linux,
while UI, vendored drivers and Windows maintenance are platform-specific. The
root `global.json` governs SDK selection from the repository root, subdirectories
and Docker. Keeping these paths avoids a large relocation-only diff during
behavioral remediation; platform scope is defined by project targets and adapter
namespaces.

Android keeps `com.usbanywhere` component/JNI names and stored preference keys
for compatibility. Its installed application ID remains `com.etherbus.android`;
new pure domain code uses `com.etherbus.core`. The Android client, simulated input,
audio/profile scaffolding and ViGEm probe were unreferenced and are removed.
Discovery compatibility remains in the active server.

Navigation state uses `rememberSaveable`. TV entry focuses the selected rail item;
Back returns from content to that item. Material 3 surfaces and dialogs use the
same explicit dark palette as the existing device cards.
Target SDK 36 remains the tested baseline; moving to a newer target SDK requires
its own foreground-service, permission and TV acceptance.

References: [.NET TimeProvider](https://learn.microsoft.com/dotnet/standard/datetime/timeprovider-overview),
[Android clocks](https://developer.android.com/reference/android/os/SystemClock),
[saved UI state](https://developer.android.com/develop/ui/compose/state-saving),
[Compose focus](https://developer.android.com/develop/ui/compose/touch-input/focus/request-focus).
