# Phase 0 Research: Persistent Virtual Gamepad Slots

## Decision 1: Pluggable `IVirtualGamepadBackend` Architecture (Windows & Linux)

- **Decision**: Define a pure backend abstraction (`IVirtualGamepadBackend`) in `EtherBus.Core` with thin OS-native adapters in `EtherBus.Service`:
  - **Windows Primary**: `HIDMaestro` (`hifihedgehog/HIDMaestro`, MIT, UMDF2 user-mode minidriver hosted by `mshidumdf.sys` + `xinputhid`, shared-memory IPC, 228 profiles including Xbox 360/One, DualSense, Switch Pro, HID force feedback).
  - **Windows Compatibility Decision**: Use HIDMaestro alone. The removed ViGEm probe could detect an installation but could not mount a controller.
  - **Linux Primary**: Use `/dev/uinput` (`BUS_USB` `045e:028e` Xbox 360 input) from managed `.NET 10` C#. [T022](tasks.md#implementation-for-user-story-3) covers `EV_FF` effect upload, erase, and playback.
  - **Future Research Spike (Optional)**: Local Loopback USB/IP Virtual X360 Gadget (`127.0.0.1` -> `usbip-win2`) only if `HIDMaestro`'s local self-signed UMDF2 cert ever blocks enterprise packaging.
- **Rationale**:
  - KMDF kernel virtual HID drivers (`cgutman/WinUHid`, `LizardByte/libvirtualhid`) require EV Code Signing + Microsoft Hardware Dev Center attestation signing, which drove `libvirtualhid` to a paid Windows license in 2026 (incompatible with EtherBus's GNU GPL v3.0 constitution).
  - `ViGEmBus` was archived in November 2023 (EOL).
  - `HIDMaestro` uses UMDF2 and the OS driver stack instead of a custom kernel virtual-HID implementation. Installation, signing policy and physical controller behavior still require target-machine acceptance.
  - On Linux, calling `/dev/uinput` directly keeps the adapter in the managed daemon. Debian packaging uses the documented .NET runtime feed.
- **Alternatives Considered**:
  1. `LizardByte/libvirtualhid` (rejected: paid Windows license).
  2. `cgutman/WinUHid` (rejected: requires paid EV attestation signing for KMDF binaries).
  3. `ViGEmBus` as sole driver (rejected: archived/EOL since 2023).
  4. Hand-rolled Loopback USB/IP X360 gadget first (deferred: high USB protocol complexity + KMDF BSOD risk + narrows initial profiles to Xbox 360).

## Decision 2: Android Background Capture Path

- **Decision**: Capture bound controllers on Android via **raw USB (`UsbDeviceConnection`)** inside the existing `UsbIpServerService` foreground service, reading 20-byte XInput interrupt-IN reports and writing 8-byte rumble interrupt-OUT reports, while excluding bound controllers from raw USB/IP `OP_REQ_DEVLIST`.
- **Rationale**: When Moonlight has focus, Android delivers `KeyEvent` and `MotionEvent` input to that activity, not to the EtherBus service. The service can still read the controller over USB if Moonlight's built-in USB driver is off. Otherwise both apps may try to claim the device on `USB_DEVICE_ATTACHED`.
- **Alternatives Considered**: Android `InputDevice` listener (rejected: blocked in background during Moonlight streams).

## Decision 3: Authenticated UDP State & Rumble Protocol

- **Decision**: Use independent per-host 256-bit runtime keys provisioned over pinned TLS after local pairing. HMAC-SHA256 authenticates UDP frames; payload confidentiality comes from the private network/tunnel. Keys rotate on restart, reconfiguration and pairing changes. Random 64-bit epochs, unsigned 32-bit sequence windows, 100 ms idle heartbeats, a configurable 500 ms dead-man timer and 30 Hz rumble limiting complete the protocol. See [control pairing](../../docs/CONTROL-PAIRING.md).
- **Rationale**: Prevents unauthorized LAN input injection, replay attacks, stuck sticks on packet loss, and rumble motor lockups.
- **Alternatives Considered**: Unauthenticated raw UDP (rejected: allows trivial remote input spoofing).

## Decision 4: XInput slot conflicts

- **Decision**: Verify actual Windows XInput indices (`0..3`) on service startup and report conflicts visibly in `EtherBus.UI` when physical controllers or Sunshine virtual pads already occupy expected slots.
- **Rationale**: Windows assigns XInput indices system-wide. If a controller connected directly to the PC already has index 0, the first EtherBus slot can have a different XInput index.
