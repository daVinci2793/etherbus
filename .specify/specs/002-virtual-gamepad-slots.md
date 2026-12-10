# Spec 002: Persistent Virtual Gamepad Slots (`EtherBus.Gamepads`)

> **Status**: Architecture Spec (Rubber-Ducked)
> **Scope**: Opt-in gamepad transport module alongside generic USB/IP (`usbip-win2` / Linux `vhci_hcd`).

---

## 1. Problem Statement
Raw USB/IP emulates physical USB hotplugs. On unrooted Android TV (NVIDIA Shield), wireless controller dongles (e.g., 8BitDo Ultimate 2 `2dc8:6013 <-> 2dc8:310b`) re-enumerate on a new Bus ID on every sleep/wake cycle. Under raw USB/IP:
1. Windows destroys and recreates the XInput device on every wake, shifting Player 1/2 slots (often landing in Player 3) and breaking games that cache controller indices at launch (Sackboy, Eden, Heroes of Time).
2. `usbip-win2` kernel retries (`ReattachMaxAttempts`) accumulate zombie connections against stale Android Bus IDs.

Generic USB/IP remains the right transport for arbitrary USB peripherals (3D printers, webcams, SDRs, flash drives, proprietary FFB wheels). For gamepads, however, a **Persistent Virtual Slot** model (analogous to Virtual Audio Cable / Voicemeeter) decouples the OS-facing controller slot from physical dongle hotplugs.

---

## 2. Core Architecture

```text
[Physical 8BitDo X-Input Dongle on Shield]
        │  Raw USB Interrupt IN/OUT (UsbDeviceConnection in Foreground Service;
        │  works in background while Moonlight is in the foreground)
        ▼
[EtherBus Android Server]
        │  Authenticated UDP State Frames (AEAD / HMAC + Per-Session Nonce + Seq#)
        │  + Reverse Rumble Feedback (rate-limited, expiry-guarded)
        ▼
[EtherBus.Service (.NET 10 LTS, Session 0 / systemd)]
        │  Pure Functional Slot Router (EtherBus.Core):
        │    (VID:PID + Serial) -> Reserved Slot 1..4
        ▼
[Persistent Virtual Gamepad Slots]
  - Windows: ViGEmBus (X360 / DS4 targets; checked at startup, explicit degraded state)
  - Linux  : /dev/uinput (BUS_USB 045e:028e Xbox 360 layout + EV_FF rumble)
```

---

## 3. Normative Design & Hardening Requirements

### 3.1 Slot Persistence & Honest XInput Guarantees
- `EtherBus.Service` creates configured virtual slots (`0..4`, customizable labels such as `Player 1`, `Player 2`) at service startup and keeps them mounted across physical controller sleep/wake and network hiccups.
- **No false XInput slot claims**: Windows XInput assigns indices `0..3` system-wide. On startup, `EtherBus.Service` verifies actual XInput slot availability and surfaces a visible conflict warning in `EtherBus.UI` if another physical controller or virtual pad (e.g., Sunshine) already holds a requested slot.
- **Sunshine Coordination**: When using Persistent Virtual Gamepad Slots, Sunshine's own virtual gamepad creation (`gamepad = disabled` in `sunshine.conf`, or Moonlight's USB driver disabled) MUST be documented and verified to prevent duplicate Player 1 input.
- **Lifecycle Boundary**: Service restart, driver crash, or slot-count reconfiguration WILL recreate virtual pads; `EtherBus.UI` reports degraded state rather than hiding resets.

### 3.2 Android Background Capture Constraint
- Android does NOT deliver `InputDevice` (`KeyEvent`/`MotionEvent`) to a background service while Moonlight is in the foreground.
- Therefore, Android capture MUST use **raw USB (`UsbDeviceConnection`)** inside `UsbIpServerService` (reading standard 20-byte XInput interrupt-IN reports and writing 8-byte XInput rumble interrupt-OUT reports), while Moonlight's built-in `UsbDriverService` is disabled so Moonlight never competes for `USB_DEVICE_ATTACHED`.
- Devices claimed by `EtherBus.Gamepads` MUST NOT simultaneously be exported over raw USB/IP (`OP_REQ_DEVLIST`).

### 3.3 Authenticated Low-Latency Transport & Dead-Man Safety
- **Authentication**: Unauthenticated UDP input injection is strictly prohibited. Clients pair once (shared 256-bit key stored in `%ProgramData%\EtherBus\` / Android EncryptedSharedPreferences); every UDP packet carries a session epoch, monotonic sequence number, and AEAD/HMAC tag. Out-of-order and replayed packets are dropped.
- **Heartbeats & Dead-Man Neutralizer**:
  - Active controllers send state updates on change PLUS periodic full-state heartbeats (every 100 ms when idle).
  - Explicit disconnect neutralizes all sticks/triggers/buttons immediately.
  - Configurable timeout (default `500 ms`) neutralizes the virtual slot if packets stop unexpectedly, preventing stuck sticks on Wi-Fi drop, and surfaces a `Disconnected` badge in `EtherBus.UI`.
- **Rumble Ownership & Expiry**: Rumble packets route ONLY to the authenticated owner of the slot, are rate-limited (max 30 Hz), and automatically zero both motors on timeout, disconnect, or slot reassignment.

### 3.4 Device Identity & Ambiguity Handling
- Bind slots by `(VID:PID + USB Serial)` when available. If two identical controllers lack unique serials, refuse silent ambiguous takeover and prompt the user in `EtherBus.UI` to assign them explicitly.

### 3.5 ViGEmBus & Linux `uinput` Driver Hygiene
- Because `ViGEmBus` is archived upstream, `EtherBus.Service` MUST detect ViGEmBus presence and version at startup, fall back cleanly to generic USB/IP if absent, and validate Session 0 access before advertising slots as ready.
- On Linux, `/dev/uinput` pads MUST implement full `EV_FF` effect upload/erase/playback and exclude EtherBus-created devices from any local capture loop.
