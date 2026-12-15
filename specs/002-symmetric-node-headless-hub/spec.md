# Feature Specification (Seed / Backlog): Symmetric Node & Headless USB-over-IP Hub

**Feature ID**: `002-symmetric-node-headless-hub`
**Created**: 2026-12-10
**Status**: Seed / Backlog (To be refined via `/speckit-specify` and `/speckit-plan` after Spec 001 real-world closeout)

## Vision & Problem Statement

Today `EtherBus.Service` runs headless on Windows and Linux (`x64`/`arm64`), but only implements the **Client (Importer)** role, while Android implements the **Host (Exporter)** role.

The goal of Spec 002 is to evolve EtherBus into a **Symmetric Node Architecture** where any node (Raspberry Pi / Linux SBC, headless Debian server, Windows HTPC, Gaming PC, or Android TV) can enable `host`, `client`, or `both` roles using the same shared contracts, turning EtherBus into an open-source, cross-platform USB-over-IP hub (sharing 3D printers, cameras, SDRs, Zigbee dongles, storage, and gamepads across Linux, Windows, and Android).

## Proposed Scope & Phasing

### Phase A: Headless Linux / Raspberry Pi / SBC as USB Host (`IUsbHostExporter`)

- Wrap mainline Linux kernel `usbip_host` (`usbip bind/unbind`) + `udev`/`sysfs` inside `EtherBus.Service` (`linux-x64` and `linux-arm64`) with zero custom kernel drivers.
- Enforce storage-safety isolation (opt-in local sharing for Mass Storage), `VID:PID` handoff policies, mDNS discovery plus an explicit saved peer registry for routed/WireGuard/Tailscale networks where broadcast discovery does not cross subnets, and our `SET_GAMEPAD_SLOTS` lease receiver (streaming local Linux USB/evdev gamepads over `UDP 3245`).
- **Export-recursion loop prevention (Mandatory Invariant)**: `IUsbHostExporter` MUST exclude any USB device whose `sysfs` ancestry includes `vhci_hcd` (so a symmetric node never re-exports a device it just imported from another peer), and local `evdev` gamepad capture MUST exclude `EtherBus Virtual Pad` `/dev/uinput` nodes.
- Provide `etherbus-cli` (talking to `/run/etherbus/control.sock`) and optional remote management from `EtherBus.UI`.

### Hardware-in-the-Loop (HIL) & Reference Hardware Strategy

- **In-kernel virtual-USB loopback testing**: Exercise real Linux `usbip_host` -> `TCP 3240` -> `vhci_hcd` attach/detach/storage-exclusion flows inside a Linux VM or SBC using kernel `dummy_hcd` + `configfs` (or `usbip-vudc`) before physical hardware runs, eliminating physical loopback cable dependencies in automated tests.
- **Reference `arm64` HIL target**: Raspberry Pi 4B (4 GB) or Raspberry Pi 5 (4 GB) running Raspberry Pi OS 64-bit (`arm64`) / Debian with native USB-A host ports, upstream-aligned `usbip_host`/`vhci_hcd`/`uinput` modules, and optional `uhubctl`-compatible powered USB hub for automated physical plug/unplug stress testing. Avoid vendor-BSP-only boards (e.g., RK3566/Allwinner images lacking standard Debian `usbip` kernels) and 512 MB boards.

### Explicit Non-Goals / Deferred Scope

- **Hardware USB OTG Gadget ("driverless dongle") mode**: Out of scope for Phases A–C. Modern Xbox/PS5 consoles reject unauthenticated USB gadgets, Linux lacks an in-kernel XInput gadget function (`f_hid` speaks standard HID only), and network-proxied raw USB enumeration is fragile under USB 2.0 timing budgets. Revisit only as a separate dedicated spec if driverless PC/Switch hardware receivers become a core goal.
- **`.NET 10` Native AOT for 512 MB SBCs**: Out of scope; `EtherBus.Service` targets standard 2 GB+ Debian/Ubuntu/Raspberry Pi OS `arm64`/`x64` nodes via framework-dependent `.deb` packages.

### Phase B: Authenticated, Typed Node-to-Node Control Plane

- Evolve the implemented pinned-TLS control plane on TCP `3246` into a typed symmetric-node contract, such as Protobuf with mutual node authentication.
- Preserve encrypted, authenticated gamepad-key provisioning and explicit identity confirmation. TCP `3241` remains read-only discovery in the current implementation.
- Support server-streaming push events (instant USB hotplug/detach and lease updates instead of polling).

### Phase C: Windows-as-Host (Optional / Secondary)

- **Gamepads**: User-mode `XInput`/`HID` capture on a Windows HTPC streaming `UDP 3245` to another Gaming PC (zero kernel drivers).
- **Generic USB**: Evaluate integrating with or delegating to `dorssel/usbipd-win` (GPL-3.0, C#/.NET) for signed WinUSB capture rather than maintaining a custom Windows USB/IP host driver.

## Open Architecture & Protocol Research Questions (for Phase 0 Research)

1. **Control Plane Serialization & Transport (Recommended Baseline)**:
   - **Candidate**: Length-prefixed **Protocol Buffers (`proto3`) over native `TLS 1.3` (`RFC 8446`) with mutual node authentication** (`SslStream` on `.NET 10`, `SSLSocket` + `protobuf-javalite` on Android). The current implementation already encrypts provisioning using pinned TLS and per-PC authorization. Evaluate typed serialization and symmetric identity migration separately.
   - **Deferred Future Option**: Trunking Control + Gamepads onto **QUIC (`RFC 9000`) + Unreliable Datagrams (`RFC 9221`)** is deferred until `.NET` ships public QUIC Datagram APIs (`dotnet/runtime#123418`) and Linux distros bundle `libmsquic` by default.
2. **Trunking vs. Split-Plane Boundary**:
   - **USB/IP Data Plane (`TCP 3240`)**: MUST preserve standard kernel-compatible Linux USB/IP binary wire format (`usbip_host` <-> `vhci_hcd` / `usbip-win2`) to avoid user-mode copy overhead; optional WireGuard/TLS tunneling only when crossing untrusted networks.
   - **Gamepad Data Plane (`UDP 3245`)**: Preserve fixed 56-byte input / 36-byte rumble binary UDP frames with 128-bit truncated HMAC-SHA256 (`RFC 2104`) to guarantee zero head-of-line blocking and sub-millisecond jitter.
3. **Multi-Client Arbitration**: Define ownership/locking semantics when multiple client PCs see the same headless Pi hub (exclusive device lease, force-steal policy, and safe disconnect).
4. **Pairing & Identity**: Define TOFU/QR/PIN pairing with persistent Ed25519/mTLS node identities so any node can trust any other node without manual key management.

## Normative References

- **Linux Kernel USB/IP Protocol Specification**: `Documentation/usb/usbip_protocol.rst` (<https://docs.kernel.org/usb/usbip_protocol.html>): normative wire format for `OP_REQ_DEVLIST`, `OP_REP_DEVLIST`, `OP_REQ_IMPORT`, `OP_REP_IMPORT`, `USBIP_CMD_SUBMIT`, `USBIP_RET_SUBMIT`, `USBIP_CMD_UNLINK`, and `USBIP_RET_UNLINK`.
- **RFC 8446**: *The Transport Layer Security (TLS) Protocol Version 1.3* (<https://www.rfc-editor.org/rfc/rfc8446>): normative transport security for authenticated Control Plane channels.
- **RFC 2104**: *HMAC: Keyed-Hashing for Message Authentication* (<https://www.rfc-editor.org/rfc/rfc2104>): normative basis for authenticated `UDP 3245` gamepad frames.
- **RFC 6762 / RFC 6763**: *Multicast DNS (mDNS)* and *DNS-Based Service Discovery (DNS-SD)*: normative LAN host discovery (`_etherbus._tcp.local`).

## Informative References

- **RFC 9000**: *QUIC: A UDP-Based Multiplexed and Secure Transport* (<https://www.rfc-editor.org/rfc/rfc9000>).
- **RFC 9221**: *An Unreliable Datagram Extension to QUIC* (<https://www.rfc-editor.org/info/rfc9221>): evaluated for future Control + Gamepad trunking.
- **.NET `System.Net.Quic` & `dotnet/runtime#123418`**: *API Proposal: QUIC Datagrams* (<https://github.com/dotnet/runtime/issues/123418>) and Microsoft Learn QUIC docs: confirms `libmsquic` dependency and lack of public .NET 10 Datagram API as of 2026.
- **`dorssel/usbipd-win`** (GPL-3.0, <https://github.com/dorssel/usbipd-win>): reference C#/.NET implementation for Windows-as-USB/IP-Host via WinUSB.
- **`vadimgrn/usbip-win2`** (GPL-3.0, <https://github.com/vadimgrn/usbip-win2>): Windows UDE/VHCI USB/IP client driver used by EtherBus.
