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
|  - Atomic state persistence (%ProgramData%\EtherBus\state.json|
|    or /etc/etherbus/state.json)                               |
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

## Persistent Virtual Gamepad Slots (`EtherBus.Gamepads`)

- Optional 0–4 persistent virtual slots managed inside `EtherBus.Service` via the pluggable `IVirtualGamepadBackend` interface:
  - **Windows primary**: `HIDMaestro` (MIT, UMDF2 user-mode minidriver, zero BSOD).
  - **Linux primary**: Native `/dev/uinput` (`BUS_USB` `045e:028e` + `EV_FF` rumble) in pure `.NET 10` C#.
  - **Windows optional compat**: Detect-only `ViGEmBus` v1.22 fallback (never bundled).
- Coexists cleanly with generic USB/IP (`usbip-win2` / `vhci_hcd`): any controller bound to a persistent slot is automatically excluded from raw USB/IP auto-attach.
- When using Persistent Virtual Gamepad Slots alongside Sunshine/Moonlight, disable Moonlight's built-in USB driver and Sunshine's virtual gamepad creation to prevent duplicate Player 1 input.

## Android TV Server (`android/`)

- **10-Foot Material 3 UI**: Left `NavigationRail` on TV, high-density horizontal device cards, `.tvFocusRing()` on every interactive element, and two-tier NN/g Progressive Disclosure on Settings.
- **Safe Defaults**: Mass storage (`0x08`) and catalog-identified `STORAGE` devices default to `isShared = false`, are omitted from TCP `3241` `LIST`, and block remote `BIND` to protect Android TV Adopted Storage SSDs.
