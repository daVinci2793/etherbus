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

## 3.5 Virtual Gamepad Backend Strategy (2026 Trade Study & Pluggable Interface)

Why so many Windows virtual HID drivers went paid in 2026: **KMDF kernel drivers** (like `WinUHid` / VHF and `libvirtualhid`'s Windows driver) require an EV Code Signing certificate and Microsoft Hardware Dev Center attestation signing to load under Secure Boot. Meanwhile, `ViGEmBus` was archived in November 2023.

To avoid vendor lock-in while staying 100% GNU GPL v3.0 / FOSS, `EtherBus.Core` defines a pure **`IVirtualGamepadBackend`** interface with explicit backend priority:

| Backend | Driver Model & Signing | License / Cost | Role in EtherBus |
|---|---|---|---|
| **1. Loopback USB/IP Virtual X360 Gadget** (`127.0.0.1` -> `usbip-win2` / `vhci_hcd`) | Reuses signed `usbip-win2` UDE driver already shipped by EtherBus (no new driver, no local root cert) | **100% FOSS (GPL v3)** | **Primary target**, gated behind **Spike 002-A** below |
| **2. `hifihedgehog/HIDMaestro`** | **UMDF2 user-mode minidriver** (`mshidumdf.sys` + `xinputhid`, shared memory, cannot BSOD, locally trusted cert, no `testsigning`) | **MIT (Active 2026)** | **Secondary Windows backend** (especially for DualSense / custom hardware profiles or if Loopback USB/IP hits UDE quirks) |
| **3. Linux `/dev/uinput`** | Native Linux kernel subsystem (`BUS_USB` `045e:028e` + `EV_FF` rumble) | **100% FOSS (Kernel)** | **Primary Linux backend** |
| **4. `ViGEmBus` v1.22** | Archived KMDF driver (pre-signed) | **EOL / Free** | **Optional detect-only compat fallback** when already installed; never bundled |
| **`cgutman/WinUHid`** | KMDF VHF framework (MIT source, requires EV attestation signing for binaries) | **MIT (unsigned)** | **Not used directly** (signing burden) |
| **`LizardByte/libvirtualhid`** | Commercial Windows driver (free `uinput` on Linux) | **Paid Windows license** | **Explicitly rejected** under GPL v3 constitution |

### Mandatory Feasibility Gate (Spike 002-A)
Before implementing the Android UDP bridge or UI slot editor, a standalone spike MUST empirically verify on Windows 11 with our pinned signed `usbip-win2` driver:
1. Full Microsoft Xbox 360 Wired Controller descriptor tree (all 4 interfaces, 153-byte config descriptor, consistent Full-Speed 12 Mbps + 4 ms IN interval) binds Microsoft's inbox `xusb22.sys` cleanly.
2. Async USB/IP v1.1.1 per-connection URB table handles concurrent `URB_SUBMIT` (IN/OUT) and atomic `URB_UNLINK` cancellation without deadlocking or double-completing.
3. 20-byte XInput IN reports pass `XInputGetState` with measured median/p99 latency, and 8-byte rumble + 3-byte LED OUT reports decode cleanly.
4. Repeated sleep/resume, service restart, and port-cleanup cycles recover cleanly without zombie `usbip-win2` retries (`ReattachMaxAttempts = 0`).
5. Loopback socket enforces exclusive local ownership and rejects duplicate imports.
