# Research & Primary-Source Technical Decisions: Spec 006 Linux Headless Gamepad Sender

**Feature**: `specs/006-linux-gamepad-sender/spec.md`

**Date**: 2026-12-18

---

## 1. Linux Kernel `evdev` UAPI Contracts (`<linux/input.h>` & `<linux/input-event-codes.h>`)

- **Decision**: Implement a pure managed .NET 10 `LibraryImport` P/Invoke adapter against `/dev/input/event*` using standard Linux `evdev` UAPI ioctls (`EVIOCGID`, `EVIOCGNAME`, `EVIOCGPHYS`, `EVIOCGUNIQ`, `EVIOCGBIT`, `EVIOCGABS`, `EVIOCSFF`, `EVIOCRMFF`, `EVIOCGEFFECTS`) and non-blocking `poll()`/`read()`/`write()`, with zero C/C++ native library dependencies.
- **Rationale**: Mirrors `LinuxUinputBackend.cs` (which already ships pure managed .NET 10 P/Invoke for `linux-x64` and `linux-arm64`). Verified directly against `<linux/input.h>` and `asm-generic/ioctl.h` on Debian 13 `aarch64` (kernel `6.18.65+rpt-rpi-v8`) and `x86_64` (kernel `6.12+`): both 64-bit architectures share identical `asm-generic/ioctl.h` bitfields and identical 64-bit struct layouts.
- **Verified Constants & Struct Sizes (`x86_64` & `aarch64`)**:
  - `EVIOCGID` (`_IOR('E', 0x02, struct input_id)`, 8 bytes) = `0x80084502`
  - `EVIOCGNAME(256)` = `0x81004506`
  - `EVIOCGPHYS(256)` = `0x81004507`
  - `EVIOCGUNIQ(256)` = `0x81004508`
  - `EVIOCGBIT(0, 8)` = `0x80084520` (event types bitmask)
  - `EVIOCGBIT(EV_KEY=1, 96)` = `0x80604521` (768 bits, covers `KEY_MAX = 0x2FF`)
  - `EVIOCGBIT(EV_ABS=3, 8)` = `0x80084523` (64 bits, covers `ABS_MAX = 0x3F`)
  - `EVIOCGBIT(EV_FF=21, 16)` = `0x80104535` (128 bits, covers `FF_MAX = 0x7F`)
  - `EVIOCGABS(abs)` = `0x80184540 + abs` (`sizeof(struct input_absinfo) == 24`: `value, minimum, maximum, fuzz, flat, resolution` as 6 x `int32`)
  - `EVIOCSFF` = `0x40304580` (`sizeof(struct ff_effect) == 48`: `type@0 (u16)`, `id@2 (s16)`, `direction@4 (u16)`, `trigger@6 (4B)`, `replay.length@10 (u16)`, `replay.delay@12 (u16)`, `u.rumble.strong_magnitude@16 (u16)`, `u.rumble.weak_magnitude@18 (u16)`)
  - `EVIOCRMFF` = `0x40044581` (`int effect_id` passed as value to `ioctl(fd, EVIOCRMFF, effectId)`)
  - `EVIOCGEFFECTS` = `0x80044584` (`out int maxEffects`)
  - `sizeof(struct input_event) == 24` (`CLong tv_sec`, `CLong tv_usec`, `ushort type`, `ushort code`, `int value`).
- **Alternatives Considered**:
  - `libevdev` C shared library via P/Invoke: adds runtime apt package dependency and extra dynamic linker coupling without simplifying the ~12 ioctls needed.
  - Raw `libusb` / `usbfs` userspace driver (like Android): breaks Bluetooth controllers (`uhid`/`hid-playstation`/`xpadneo`), requires per-controller HID report parsers for every vendor, and fights Linux kernel input drivers. Linux `evdev` unifies USB and Bluetooth gamepads behind the kernel's standardized `BTN_GAMEPAD` / `ABS_*` / `FF_RUMBLE` ABI.

---

## 2. Gamepad Classification & Anti-Loopback Invariant

- **Decision**:
  1. Classify an `evdev` node as a **Physical Gamepad** when:
     - `EV_KEY` is set in `EVIOCGBIT(0)` and `BTN_SOUTH (0x130)` / `BTN_GAMEPAD` is set in `EVIOCGBIT(EV_KEY)` (allowing digital-only retro USB pads that lack `EV_ABS` as permitted by `docs.kernel.org/input/gamepad.html`).
     - Non-gamepad classes (`INPUT_PROP_ACCELEROMETER`, keyboards with `KEY_A`+`KEY_ENTER` without `BTN_SOUTH`, or mice with `REL_X`/`REL_Y` without `BTN_SOUTH`) are strictly rejected.
  2. Enforce **anti-loopback** (`SC-004`) by inspecting `/sys/class/input/eventN/device` canonical realpath AND `EVIOCGID`/`EVIOCGNAME`/`EVIOCGUNIQ`:
     - Exclude any device whose canonical sysfs path contains `/sys/devices/virtual/input/` (covers 100% of `/dev/uinput` virtual devices, including `LinuxUinputBackend`).
     - Exclude any device whose canonical sysfs path contains `/vhci_hcd.` (imported USB/IP devices on symmetric nodes).
     - Exclude `BUS_VIRTUAL (0x06)` and any device whose name starts with `EtherBus Virtual Pad`.
     - For `/sys/devices/virtual/misc/uhid/` (used by BlueZ BLE HOGP controllers), **fail closed** unless `BusType == BUS_BLUETOOTH (0x05)` AND `EVIOCGUNIQ` contains a valid Bluetooth MAC (`XX:XX:XX:XX:XX:XX`) so arbitrary userspace `uhid` fakes cannot bypass anti-loopback.
- **Rationale**: In Linux, every `/dev/uinput` device lives under `/sys/devices/virtual/input/input*` regardless of whether its `InputId.BusType` is set to `BUS_USB (0x03)` (note `LinuxUinputBackend` sets `BusType = BUS_USB` with Microsoft `045e:028e` so games recognize it as an Xbox 360 pad). Checking `/sys/devices/virtual/input/` via sysfs realpath catches `uinput` devices 100% reliably even when they spoof `BUS_USB`, while still allowing real Bluetooth (`BUS_BLUETOOTH` under `/sys/devices/.../hci0/...` or verified BlueZ `/uhid/`).
- **Important Bluetooth `uhid` sysfs detail**: Modern BlueZ (`bluetoothd`) creates BLE HOGP gamepads via `/dev/uhid`, whose sysfs device path is `/sys/devices/virtual/misc/uhid/<dev>/input/inputN`, not under `/sys/devices/virtual/input/`. Classic Bluetooth HIDP devices live under `/sys/devices/.../bluetooth/hci0/.../input/inputN`. Therefore excluding `/sys/devices/virtual/input/` (exact prefix for `uinput` devices) excludes 100% of `/dev/uinput` virtual gamepads and still admits both classic Bluetooth HIDP and BLE HOGP (`uhid`) controllers.
- **Alternatives Considered**: Matching only `EtherBus Virtual Pad` by name (too fragile if another uinput virtual pad exists); excluding all `/sys/devices/virtual/` (would break BLE HOGP gamepads using `uhid`).

---

## 3. Axis Normalization, Calibration, Polarity & Button Mapping

- **Decision**: Implement pure `LinuxEvdevGamepadMapper` in `EtherBus.Core` taking queried `EvdevAxisCalibration` (`Min`, `Max`, `Flat`) per axis code and raw `(Type, Code, Value)` events, emitting canonical `GamepadInputState`:
  - **Buttons (`EV_KEY`)**:
    - `BTN_SOUTH (0x130)` -> `0x0001` (A), `BTN_EAST (0x131)` -> `0x0002` (B), `BTN_WEST (0x134)` -> `0x0004` (X), `BTN_NORTH (0x133)` -> `0x0008` (Y)
    - `BTN_TL (0x136)` -> `0x0010` (LB), `BTN_TR (0x137)` -> `0x0020` (RB)
    - `BTN_SELECT (0x13A)` -> `0x0040` (Back), `BTN_START (0x13B)` -> `0x0080` (Start), `BTN_MODE (0x13C)` -> `0x0100` (Guide)
    - `BTN_THUMBL (0x13D)` -> `0x0200` (LS), `BTN_THUMBR (0x13E)` -> `0x0400` (RS)
    - Digital D-pad fallbacks: `BTN_DPAD_UP (0x220)` -> `0x1000`, `BTN_DPAD_DOWN (0x221)` -> `0x2000`, `BTN_DPAD_LEFT (0x222)` -> `0x4000`, `BTN_DPAD_RIGHT (0x223)` -> `0x8000`
    - Digital trigger fallbacks (for controllers without analog triggers, e.g. Switch Pro): `BTN_TL2 (0x138)` -> `LeftTrigger = 255/0`, `BTN_TR2 (0x139)` -> `RightTrigger = 255/0` when analog trigger axis absent or unused.
  - **Axes (`EV_ABS`)**:
    - Sticks: `ABS_X (0x00)` -> `LeftStickX`, `ABS_Y (0x01)` -> `LeftStickY` (**inverted**: Linux evdev negative = UP, EtherBus/XInput positive = UP), `ABS_RX (0x03)` -> `RightStickX`, `ABS_RY (0x04)` -> `RightStickY` (**inverted**).
      - Calibration formula: map `[Min, Max]` linearly to `[-32768, 32767]` using `double` arithmetic (`t = Clamp((value - min) / (max - min), 0, 1)` -> `raw = Round(t * 65535 - 32768)`), applying optional negation for Y axes (`Math.Clamp(-raw, -32768, 32767)`). The formula works identically for signed `-32768..32767` (Xbox/8BitDo) and unsigned `0..255` (DualSense/DualShock/HID generic).
    - Triggers: `ABS_Z (0x02)` -> `LeftTrigger`, `ABS_RZ (0x05)` -> `RightTrigger`, with fallbacks `ABS_BRAKE (0x0A)` / `ABS_HAT2Y (0x15)` -> `LeftTrigger` and `ABS_GAS (0x09)` / `ABS_HAT2X (0x14)` -> `RightTrigger` per Linux `gamepad.html`. Analog trigger axes take precedence over digital `BTN_TL2`/`BTN_TR2` when present. Trigger values map `[Min, Max]` linearly to `[0, 255]`.
    - Hat D-pad: `ABS_HAT0X (0x10)` (`<0` -> Left `0x4000`, `>0` -> Right `0x8000`), `ABS_HAT0Y (0x11)` (`<0` -> Up `0x1000`, `>0` -> Down `0x2000`), OR-combined with digital `BTN_DPAD_*` so neither cancels the other.
  - **Initial Sync & `SYN_DROPPED` Recovery**:
    - On open, query both `EVIOCGKEY(96)` (`0x80604518`) for currently held buttons and `EVIOCGABS(code)` for every calibrated axis so held buttons/sticks at connect time are reflected immediately.
    - Whenever `ev.Type == EV_SYN && ev.Code == SYN_DROPPED (3)`, discard stale partial state until the next `SYN_REPORT`, re-query `EVIOCGKEY` + all `EVIOCGABS` axes, and emit a synchronized state frame per `docs.kernel.org/input/event-codes.html`.
  - **Sequence Rollover**: Rotate the 64-bit random `SessionEpoch` and reset `SequenceNumber = 1` before `SequenceNumber` approaches `uint.MaxValue` (`>= 0xFFFF_0000u`) since `GamepadSlotRouter` uses strictly increasing unsigned comparison within an epoch.

---

## 4. Force-Feedback Rumble Playback (`EVIOCSFF` + `EV_FF`)

- **Decision**: For each rumble-capable stream session (`FF_RUMBLE` bit set in `EVIOCGBIT(EV_FF)`):
  - Maintain a single reusable uploaded `ff_effect` slot (`id = -1` on first upload, then reuse kernel-assigned `id` on updates).
  - Scale `LargeMotor` (`0..255`) -> `strong_magnitude = (ushort)(large * 257)` (`0..65535`) and `SmallMotor` (`0..255`) -> `weak_magnitude = (ushort)(small * 257)` (`0..65535`).
  - Use **`replay.length = 0`** (indefinite duration until explicitly stopped) because Windows `RumbleDispatcher` transmits rumble frames on intensity change rather than periodic keepalive refreshes. Stopping is guaranteed by: (a) explicit zero-rumble packet writing `{ EV_FF, effectId, 0 }`, (b) immediate `{ EV_FF, effectId, 0 }` + `EVIOCRMFF` in stream `finally` on disconnect/lease-expiry/revocation/shutdown, and (c) kernel `evdev` automatically erasing all effects uploaded by an fd whenever the fd closes (even on `SIGKILL`).
  - Validate inbound 36-byte UDP rumble packets via `GamepadUdpCodec.DecodeRumbleFrame`, verifying `SlotIndex`, active `SessionEpoch`, and strictly monotonic `SequenceNumber`.

---

## 5. Lease Ownership, Multi-PC Safety & `usbip-host` Mutual Exclusion

- **Decision**:
  - Port Android's pure `GamepadLeaseReducer` into `EtherBus.Core` (`GamepadLeaseEngine`) with explicit `OwnerClientId` tracking and **serialized authorization revalidation**:
    - Inside the lease lock, re-check `HubIdentityStore.IsClientAuthorized(clientId)` immediately before applying `ApplyLease`. This closes the race where a pre-authenticated `SET_GAMEPAD_SLOTS` could install a lease after a concurrent `UNPAIR`/`revoke`.
    - Preserve distinct `"LEASE_BUSY"` error code through `RemoteControlClient.cs` (rather than collapsing to generic `CONTROL_DENIED`).
  - **Atomic USB Ownership Coexistence with `usbip-host` (`HubHostWorker`)**:
    - `HubHostWorker` treats both `Active` and `Attaching` (in-flight `ImportDeviceAsync`) as busy raw-USB ownership under `_stateLock`.
    - When `HubHostWorker` reconciles or prepares an off-lock `BindDevice`, it checks `IGamepadLeaseCoordinator.IsUsbDeviceClaimedByGamepadLease(hwid, serial)` both under `_stateLock` and during pre-bind revalidation. Non-busy USB gamepads are yielded to native Linux input drivers (`xpad`/`hid-generic`) for the duration of the lease.
  - **Serial-Aware Windows Slot Picker (`GamepadSlotEditor.cs`)**:
    - Update `GamepadSlotEditor.BuildDeviceChoices` so identical devices with distinct serials are not collapsed by `(host, hardwareId)`, include `DiscoveredHost.Gamepads` (USB + Bluetooth) with transport badge, and carry `Serial` into `GamepadSlotConfig.BoundSerial` on selection.
    - Existing `v2.3.x` clients continue to work via `SET_GAMEPAD_SLOTS` when binding by `vid:pid` (and serial when manually entered); updated clients gain automatic USB + Bluetooth discovery via `LIST.gamepads`.

---

## 6. Hotplug Discovery & Threading Model

- **Decision**:
  - Reuse Linux netlink `NETLINK_KOBJECT_UEVENT` (already implemented in `LinuxUsbUeventMonitor`, or a lightweight input-subsystem filter listening for `SUBSYSTEM=input` `add`/`remove` events) combined with a bounded periodic fallback rescan (every 2 seconds while a lease is active, or on-demand for `LIST`/`status`).
  - Each active matched slot runs a dedicated lightweight managed reader loop (`poll()` with 20 ms timeout so idle heartbeats fire every ~100 ms and cancellation exits in <= 20 ms) plus a single shared UDP receiver task per active lease handling reverse `EBRB` rumble frames for Slots 1..4.
  - Because `GamepadSlotWorker` uses a single `UdpClient` on port 3245 and sends rumble replies back to the sender's UDP source `(IP, port)` from which it received input frames, each slot (or the lease's shared UDP socket) receives its rumble frames directly on the same ephemeral UDP socket used to send `EBGP` input frames.
- **Rationale**: Matches `GamepadUdpBridge.kt` on Android 1:1 (which sends `EBGP` and receives `EBRB` on the same `DatagramSocket`) and works across NAT/firewalls/VLANs without opening extra listening ports on the Linux hub.
