# Phase 0 Research: Persistent Virtual Gamepad Slots

## Decision 1: Pluggable `IVirtualGamepadBackend` Architecture (Windows & Linux)

- **Decision**: Define a pure backend abstraction (`IVirtualGamepadBackend`) in `EtherBus.Core` with thin OS-native adapters in `EtherBus.Service`:
  - **Windows Primary**: `HIDMaestro` (`hifihedgehog/HIDMaestro`, MIT, UMDF2 user-mode minidriver hosted by `mshidumdf.sys` + `xinputhid`, shared-memory IPC, 228 profiles including Xbox 360/One, DualSense, Switch Pro, HID force feedback).
  - **Windows Optional Compat Fallback**: Detect-only `ViGEmBus` v1.22 (if already installed on the machine; never bundled).
  - **Linux Primary**: Direct `/dev/uinput` (`BUS_USB` `045e:028e` Xbox 360 + `EV_FF` rumble) in pure managed `.NET 10` C# (~120 lines of `ioctl`, zero C++ toolchain or `.so` bundling).
  - **Future Research Spike (Optional)**: Local Loopback USB/IP Virtual X360 Gadget (`127.0.0.1` -> `usbip-win2`) only if `HIDMaestro`'s local self-signed UMDF2 cert ever blocks enterprise packaging.
- **Rationale**:
  - KMDF kernel virtual HID drivers (`cgutman/WinUHid`, `LizardByte/libvirtualhid`) require EV Code Signing + Microsoft Hardware Dev Center attestation signing, which drove `libvirtualhid` to a paid Windows license in 2026 (incompatible with EtherBus's GNU GPL v3.0 constitution).
  - `ViGEmBus` was archived in November 2023 (EOL).
  - `HIDMaestro` runs in user mode (UMDF2), cannot BSOD Windows, requires no EV cert or `testsigning` boot mode, and avoids reinventing a full async USB/IP v1.1.1 device emulator with 153-byte descriptor trees and `URB_UNLINK` race surfaces.
  - On Linux, `libvirtualhid` is itself a C++ wrapper over `/dev/uinput` / `/dev/uhid`; calling `/dev/uinput` directly from `.NET 10` keeps `dotnet publish -r linux-x64` / `linux-arm64` a single self-contained managed binary.
- **Alternatives Considered**:
  1. `LizardByte/libvirtualhid` (rejected: paid Windows license).
  2. `cgutman/WinUHid` (rejected: requires paid EV attestation signing for KMDF binaries).
  3. `ViGEmBus` as sole driver (rejected: archived/EOL since 2023).
  4. Hand-rolled Loopback USB/IP X360 gadget first (deferred: high USB protocol complexity + KMDF BSOD risk + narrows initial profiles to Xbox 360).

## Decision 2: Android Background Capture Path

- **Decision**: Capture bound controllers on Android via **raw USB (`UsbDeviceConnection`)** inside the existing `UsbIpServerService` foreground service, reading 20-byte XInput interrupt-IN reports and writing 8-byte rumble interrupt-OUT reports, while excluding bound controllers from raw USB/IP `OP_REQ_DEVLIST`.
- **Rationale**: Android does not deliver `InputDevice` (`KeyEvent`/`MotionEvent`) to background services while Moonlight occupies the foreground Activity. Raw USB inside our foreground service works reliably while Moonlight is streaming, and documenting "Disable Moonlight's built-in USB driver" eliminates `USB_DEVICE_ATTACHED` contention.
- **Alternatives Considered**: Android `InputDevice` listener (rejected: blocked in background during Moonlight streams).

## Decision 3: Authenticated UDP State & Rumble Protocol

- **Decision**: Use a paired 256-bit pre-shared key (exchanged once during pairing and stored in `%ProgramData%\EtherBus\` / Android EncryptedSharedPreferences) with HMAC-SHA256 (or ChaCha20-Poly1305) authentication, per-session 64-bit epoch, monotonic 32-bit sequence window, 100 ms idle full-state heartbeats, configurable 500 ms dead-man neutralizer, and 30 Hz rate-limited rumble with automatic motor shutoff on disconnect.
- **Rationale**: Prevents unauthorized LAN input injection, replay attacks, stuck sticks on packet loss, and rumble motor lockups.
- **Alternatives Considered**: Unauthenticated raw UDP (rejected: allows trivial remote input spoofing).

## Decision 4: Honest XInput Slot Attribution

- **Decision**: Verify actual Windows XInput indices (`0..3`) on service startup and report conflicts visibly in `EtherBus.UI` when physical controllers or Sunshine virtual pads already occupy expected slots.
- **Rationale**: Windows assigns XInput indices system-wide; EtherBus cannot forcibly evict hardware controllers plugged directly into the PC, so surfacing conflicts honestly is superior to silent misattribution.
