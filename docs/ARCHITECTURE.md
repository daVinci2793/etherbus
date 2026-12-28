# EtherBus Architecture

## Design Overview

On Windows and Linux, `EtherBus.Service` owns the devices and network connections. The Windows desktop app runs without elevation and sends requests to the service over local IPC. `EtherBus.Core` decides how to handle each request without opening devices or sockets.

```text
+---------------------------------------------------------------+
|  Local clients:                                               |
|  - EtherBus.UI (Windows 11 Fluent, asInvoker, zero UAC;       |
|    auto-spawns --ephemeral sidecar if no system service)      |
|  - etherbus-cli / etherbus-service (Linux local CLI)          |
|  Render immutable ServiceSnapshot, send typed IpcRequest      |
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

`EtherBus.Service` mounts up to four virtual controllers at startup through `IVirtualGamepadBackend`. With zero slots configured, the service skips this step.

- Windows: `HIDMaestro` (MIT, UMDF2 user-mode minidriver), verified against its pinned release hash before it loads. Report adapters are compiled when a slot mounts. Rumble output decoding covers all four emulated profiles: `Xbox360` XUSB/HID, `XboxOne` XUSB/BT HID `0x03`, and `DualSense` and `SwitchPro` via HIDMaestro `OutputDecoded`.
- Linux: native `/dev/uinput` in pure `.NET 10` C#, with `BUS_USB` `045e:028e`, `UI_ABS_SETUP` ranges, D-pad hats, `EV_KEY` buttons, and `EV_FF` `FF_RUMBLE` upload/erase/play handling.

The choice of driver depends on what the PC needs to see:

| Connection | Use it for |
|---|---|
| Virtual slot (`UDP 3245`) | Gamepads that should keep their slot while asleep. Linux hosts read USB and Bluetooth controllers through `evdev`; Android TV hosts read USB XInput reports. See [controller support](../README.md#platforms-and-gamepad-support). |
| USB/IP (`TCP 3240`) | The original USB device, including steering wheels, HOTAS flight sticks, pedals, cameras, and audio interfaces. This preserves access to native vendor software and DirectInput HID PID 1.0 force feedback. |

On Android, the USB/IP worker and the native `usbfs` reaper run at low-latency audio/input priority. They use `TCP_NODELAY`, `IPTOS_LOWDELAY`, zero-alloc URB reply headers and cached JNI array classes.

USB/IP auto-attach (`usbip-win2` / `vhci_hcd`) skips controllers assigned to virtual slots so one controller doesn't send input twice.

When [Sunshine and Moonlight](../README.md#sunshine-and-moonlight) forward the same controller as EtherBus, the PC can see two virtual gamepads for a single device.

## Android TV Server (`android/`)

`android:core` (`com.etherbus.core`) is a Kotlin JVM library with no `android.*` imports. `GamepadLeaseReducer` handles idempotent `NOOP_RENEW` requests, the 35-second lease timeout, and serial-number matching for identical controllers (see the [persistent gamepad slots spec](../specs/001-persistent-gamepad-slots/spec.md)). `GamepadUdpCodec` handles the 56-byte input and 36-byte rumble frames authenticated with HMAC-SHA256. `XInputReportParser` decodes 20-byte reports and decides when to clear stale input. `CoreResult<T>` and `UsbStoragePolicy` also live here.

`android:app` (application ID `com.etherbus.android`) is the imperative Android shell:

- `AppContainer` wires dependencies explicitly. Structured concurrency uses `SupervisorJob` and `lifecycleScope`, which are cancelled in `onDestroy()`.
- `DeviceOwnershipCoordinator` inside `UsbHostManager` coordinates raw USB/IP (`RAW_USBIP`) and persistent gamepad (`GAMEPAD_SLOT`) ownership of USB handles atomically. A gamepad lease preempts a matching raw USB/IP owner. Before a reconfiguration restarts a stream, `GamepadStreamOrchestrator` waits for the old stream handle to be released. The serial-aware share policy re-evaluates identical devices after permission reveals their serial numbers.
- `UrbSession` owns a duplicate descriptor and is backed by `ControlTransferRunner`, `IsochronousTransferCodec` and `UsbDescriptorHelper`. USB/IP teardown is ordered: shutdown cancels work, waits for control transfers and the reaper, closes the Android connection, then destroys native state. Unlinked control transfers are purged immediately from the 32-slot bounded executor queue. Submit and unlink responses share one serialization gate.
- `ControlPlaneServer` handles UDP discovery and two TCP listeners: read-only `3241` and TLS `3246`. The TCP listeners share 32 client permits, an 8 KiB request limit, and a 2.5-second deadline. The USB/IP port setting cannot use ports `3241` or `3246`. If binding to an explicit address fails, the listener stops rather than falling back to `0.0.0.0`. TLS listener errors appear in `STATUS` and the TV UI. USB/IP accepts 16 clients, limits partial frames to 5 seconds, and caps pending data at 8 MiB per session.
- Every current storage attachment needs explicit local approval, and each listing and acquisition path checks current identity and policy.
- The updater verifies an APK's SHA-256 and, after local permission is granted, hands it to Android's package installer. Installer handoff failures and permission failures have distinct UI states.
- The Material 3 `NavigationRail` has three tabs. `Server` lists USB devices in horizontal cards, `Gamepad` shows live, read-only slot data, and `Settings` groups advanced options under a second level. `.tvFocusRing()` marks the control that has D-pad focus.

## Domain and effect boundaries

Protocol decoding, configuration validation, storage-export authorization and reconciliation produce values or decisions before an adapter performs I/O. The Android lease reducer takes the current snapshot and elapsed time and returns the next snapshot. The .NET slot router works differently: it is a small synchronized state holder with deterministic decisions, not an immutable reducer. It owns at most four slot cursors and receives both elapsed time and UTC observations. Native handles, socket ownership and persistence stay in service adapters.

On .NET, `IpcTransportListener` owns the Windows Named Pipe and Linux Unix Domain Socket accept loops. It keeps an owned listener open while every client slot is busy, and it bounds per-command dispatch. `ServiceSnapshotStore` manages thread-safe snapshot and normalized slot state, and `NamedPipeIpcServer` routes IPC commands. `GamepadSlotWorker` groups paired Linux and Android leases by certificate fingerprint. It delegates rate-limited, order-preserving rumble transmission to `RumbleDispatcher`. Under one lock, the dispatcher serializes limiter decisions, per-slot test-rumble generation arbitration, UDP sends and ownership revocation. `EtherBus.UI` keeps sidecar lifecycle in `SidecarManager` and splits view logic into focused partial files: `MainWindow.Devices.cs`, `MainWindow.Gamepads.cs`, `MainWindow.Diagnostics.cs`, `MainWindow.Settings.cs`, `GamepadTesterPanel.cs` and `TextInputDialog.cs`.

`GamepadSlotWorker` serializes native remounts, incoming frames and neutralization through one routing semaphore. Slow TLS renewals use a separate configuration semaphore. The two semaphores bound coordination without an actor framework and without allocating a new slot graph for every report.

The desktop UI polls the service and checks the content version before rebuilding a view. Skipping unchanged views preserves focus during edits, and the service caches expensive probes.

Elapsed time drives dead-man expiry, packet-rate windows and rumble limits. Android reads `SystemClock.elapsedRealtime`, which includes deep sleep, and .NET uses `TimeProvider` timestamps. Suspend behavior depends on the platform clock and requires acceptance testing on target machines, as described in the [audit register](AUDIT-REMEDIATION.md#external-acceptance).

Gamepad packets use a fixed binary codec and cached native report writers. JSON carries configuration and bounded IPC messages, so changes to JSON serialization do not affect the per-packet path. `EtherBus.Service` uses compile-time `[LoggerMessage]` logging (`EtherBusLog.cs`, enforced via `CA1873`), while source-generated JSON remains deferred unless profiling or trimming requirements justify it. The reflection-based HIDMaestro adapter and WPF build without trimming or AOT.

## Repository and compatibility boundaries

The .NET workspace under `windows/` includes the cross-platform Core and Service projects alongside the Windows UI, vendored drivers, and maintenance code. The root `global.json` selects the SDK for local and Docker builds.

The Android application ID is `com.etherbus.android`, and the Kotlin domain library uses `com.etherbus.core`. Android retains the `com.usbanywhere` component names, JNI names, and preference keys for compatibility with existing installations.

Navigation state uses `rememberSaveable`. Entering the TV UI focuses the selected rail item, and Back returns from content to that item. Material 3 surfaces and dialogs use the same explicit dark palette as the device cards. Target SDK 36 is the tested baseline. Moving to a newer target SDK needs its own acceptance testing of foreground services, permissions and TV behavior.

References: [.NET TimeProvider](https://learn.microsoft.com/dotnet/standard/datetime/timeprovider-overview), [Android clocks](https://developer.android.com/reference/android/os/SystemClock), [saved UI state](https://developer.android.com/develop/ui/compose/state-saving), [Compose focus](https://developer.android.com/develop/ui/compose/touch-input/focus/request-focus).
