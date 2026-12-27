# Feature Specification: Linux Headless Gamepad Sender

**Feature Branch**: `006-linux-gamepad-sender`

**Created**: 2026-12-18

**Status**: Implemented (shipped in v2.4.0; all tasks in [tasks.md](tasks.md) complete).

**Input**: User description: "Bring Linux symmetric nodes (such as Raspberry Pi 4B) to full gamepad streaming feature parity with Android hosts: stream physical USB and Bluetooth gamepads connected to a Linux hub into persistent virtual gamepad slots on paired Windows or Linux gaming machines, including bidirectional force-feedback rumble, authoritative slot leases from the paired gaming machine, anti-loopback protection on symmetric nodes, and clean coexistence with raw USB device export."

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Stream Physical Controllers from a Linux Hub to a Gaming Machine (Priority: P1)

A player connects a controller to a Raspberry Pi by USB or Bluetooth and assigns it to one of four slots on a paired Windows or Linux PC. The controller keeps that assignment when unplugged and reconnected or when the PC restarts. The hub maps its buttons, D-pad, triggers, and both sticks without per-game scripts or configuration.

**Why this priority**: A player who moves a controller from Android TV to a Linux hub should be able to keep using the same virtual gamepad on the PC.

**Independent Test**: Pair the Linux hub with a Windows or Linux PC and assign a USB or Bluetooth controller to slot 1. In the PC's gamepad tester, check each standard button, D-pad direction, trigger range, and stick axis.

**Acceptance Scenarios**:

1. **Given** a Linux hub paired with a gaming machine and a physical gamepad connected to the hub, **When** the gaming machine assigns that controller to a virtual gamepad slot, **Then** the Linux hub accepts the authoritative slot assignment and begins streaming live controller input to that slot within 2 seconds.
2. **Given** an active streaming session on Slot 1, **When** the player moves analog sticks, pulls analog triggers, presses face/shoulder/stick/menu buttons, or uses the D-pad, **Then** the gaming machine's virtual controller reflects all inputs accurately with standard directional polarity and neutral resting state.
3. **Given** an active streaming session, **When** the physical controller is unplugged or powered off and later reconnected to the Linux hub, **Then** the Linux hub immediately signals a neutral/disconnected state while the controller is absent. Streaming resumes automatically to the same assigned slot once the controller reconnects.
4. **Given** a paired gaming machine running the existing desktop or headless client, **When** the gaming machine discovers available devices on the Linux hub, **Then** connected physical gamepads (both USB and Bluetooth) are visible for slot binding alongside eligible USB devices.

---

### User Story 2 - Bidirectional Force-Feedback Rumble Playback (Priority: P1)

When a game requests rumble, the PC sends the low-frequency (heavy) and high-frequency (light) motor levels to the Linux hub. The hub stops the motors when the game sends a stop command, the controller disconnects, or the lease ends.

**Why this priority**: If the PC disconnects during a rumble effect, the hub must stop the motors even if the game's stop command never arrives.

**Independent Test**: Trigger separate heavy and light pulses from the PC. Check which motor runs on the physical controller and verify that vibration stops both at the end of the test and when the session ends early.

**Acceptance Scenarios**:

1. **Given** an active controller stream with a rumble-capable physical gamepad on the Linux hub, **When** the gaming machine sends low-frequency and/or high-frequency rumble commands for that slot, **Then** the physical controller vibrates proportionally to the requested motor intensities.
2. **Given** a controller that is currently vibrating, **When** the gaming machine sends zero-intensity rumble, unassigns the slot, shuts down, or revokes pairing, **Then** the Linux hub stops vibration on the physical controller within 1 second.
3. **Given** a physical controller without force-feedback hardware, **When** the gaming machine sends rumble commands for its slot, **Then** input streaming continues uninterrupted without errors or dropped frames.

---

### User Story 3 - Multi-Controller Disambiguation, Anti-Loopback, and Raw USB Coexistence (Priority: P2)

A Linux machine can host physical controllers and receive virtual controllers at the same time. The sender must ignore the virtual devices and use a unique identifier to distinguish two controllers of the same model. If both lack an identifier, the hub reports the ambiguity instead of assigning them in discovery order.

**Why this priority**: Discovery order can change when players reconnect. A hub that also acts as a client can feed its own input back to itself, and a USB/IP export can take a controller away from the input driver.

**Independent Test**: Run a hub in `both` mode and verify that its local virtual controller is absent from discovery. Connect two identical controllers without serials and check that the hub reports an ambiguous match. Confirm that raw USB/IP cannot claim a controller in an active virtual slot.

**Acceptance Scenarios**:

1. **Given** two identical controllers with distinct unique identifiers (such as USB serial numbers or Bluetooth addresses) bound to Slots 1 and 2, **When** both controllers connect in any order, **Then** each controller always streams to its assigned slot.
2. **Given** two identical controllers with no unique identifier and a slot binding that specifies only hardware vendor/product identity, **When** both controllers are connected simultaneously, **Then** the Linux hub fails closed for the ambiguous identity rather than guessing which physical controller owns which slot.
3. **Given** a symmetric Linux node that has virtual gamepads mounted locally as a receiver, **When** the gamepad sender enumerates local input devices, **Then** all locally created virtual gamepads are strictly excluded and cannot be advertised or streamed.
4. **Given** a physical USB gamepad that is also matched by a raw USB export rule on the same Linux hub, **When** an active gamepad slot lease claims that controller (or while a raw USB client holds an active pass-through session on it), **Then** the two modes enforce mutual exclusion so neither mode disrupts an active session in the other.

---

### User Story 4 - Lease Expiry, Peer Revocation, and Operator Observability (Priority: P3)

The PC stores slot assignments and renews a lease on the hub. The hub keeps that lease in memory and releases the controllers when it expires or an administrator revokes the PC's pairing. Releasing a controller stops input and rumble. Operators can inspect the lease, detected controllers, and stream status through the Linux CLI and telemetry.

**Why this priority**: A PC that goes to sleep should not keep a second paired PC from using the controllers after the lease expires.

**Acceptance Scenarios**:

1. **Given** an active gamepad lease on the Linux hub, **When** the gaming machine stops renewing the lease beyond the lease lifetime, **Then** the Linux hub expires the lease, stops all active controller streams and rumble, and transitions to idle without retaining stale bindings on disk.
2. **Given** an active gamepad lease from a paired gaming machine, **When** the gaming machine unpairs or an administrator revokes that peer on the Linux hub, **Then** the hub immediately invalidates the lease, stops streaming and rumble, and rejects further commands from that credential.
3. **Given** a running Linux hub with connected controllers and/or active leases, **When** an administrator checks local hub status or remote metrics, **Then** connected physical gamepads, active slot stream states, and lease health are accurately reported without exposing session keys.

---

### Edge Cases

- **Unsupported or non-gamepad input devices**: Keyboards, mice, touchpads, power buttons, accelerometers, and audio jack switches attached to the Linux hub MUST NOT be classified as gamepads or advertised for slot binding.
- **Controller axis range variation**: Different controller families report different raw axis bounds (such as unsigned `0..255` sticks/triggers, signed `-32768..32767` sticks, `0..1023` triggers, or missing analog triggers represented as digital buttons); all MUST normalize to the canonical trigger and stick ranges with resting centers producing near-zero output.
- **D-pad representation variation**: Controllers that report D-pad as digital directional buttons instead of a hat axis (or vice versa) MUST both map to the canonical D-pad state.
- **Unauthenticated or spoofed traffic**: Unauthenticated slot configuration commands, invalid session keys, tampered rumble frames, or rumble frames with stale session epochs or out-of-order sequences MUST be silently discarded or rejected without affecting active gameplay.
- **Multi-PC contention**: If a second paired gaming machine attempts to push conflicting gamepad slot assignments while another paired client holds an active lease, the hub MUST handle ownership deterministically and reject unauthorized takeover or clearly transition ownership only according to defined lease rules without interleaving two destinations on one controller.
- **Hub reboot or service restart**: Because gamepad slot leases are held in memory only, a restarted Linux hub service starts with zero active leases. It recovers automatically on the gaming machine's next lease renewal cycle, with no manual intervention.
- **Read-only permission or busy input device**: If a controller input node cannot be opened or disconnects mid-read, only that controller's stream reports an error/waiting state; other active controller streams and raw USB exports continue uninterrupted.
- **Unattended wireless sleep**: When a Bluetooth controller enters idle sleep and later wakes up, the hub MUST emit a disconnect/neutral state when the controller disappears and automatically re-acquire the device upon wake without restarting the hub service.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: The Linux hub MUST accept authenticated gamepad slot lease provisioning commands from paired gaming machines over the existing encrypted control channel, reusing the exact lease payload contract already sent by desktop clients (target port, 256-bit session key, configuration hash, bounded lease lifetime, and 1 to 4 slot bindings).
- **FR-002**: The Linux hub MUST derive the outbound streaming destination address from the authenticated control-channel peer address rather than blindly trusting an unverified destination address, while preserving configuration-hash compatibility with existing clients.
- **FR-003**: The Linux hub MUST hold gamepad slot leases and session keys strictly in memory (never persisting lease bindings or session keys to disk), MUST enforce a bounded lease lifetime (clamped to a minimum of 10 seconds and maximum of 120 seconds, defaulting to 35 seconds) measured on a monotonic clock, and MUST treat identical renewals as non-disruptive lifetime extensions.
- **FR-004**: The Linux hub MUST immediately revoke any active gamepad lease held by a paired peer when that peer unpairs or is revoked by a local administrator, halting input streaming, stopping rumble, and discarding the peer's session key.
- **FR-005**: The Linux hub MUST continuously discover connected physical gamepads (wired USB and wireless Bluetooth) and respond to controller connect/disconnect events within 1 second without requiring a service restart.
- **FR-006**: The Linux hub MUST accurately filter input devices so only genuine game controllers are classified as gamepads, and MUST strictly exclude keyboards, mice, non-gamepad input peripherals, and any locally created virtual controllers (anti-loopback invariant).
- **FR-007**: The Linux hub MUST advertise discovered physical gamepads in its authenticated device discovery response (including hardware vendor/product identity, human-readable name, unique identifier when available, and connection transport/eligibility) so existing gaming machine interfaces can bind them into persistent virtual slots.
- **FR-008**: The Linux hub MUST resolve slot bindings deterministically: matching exact hardware identity plus unique identifier first, then matching unique hardware-identity-only bindings when exactly one unclaimed matching controller is present, and failing closed (leaving the slot unbound and reporting ambiguity) whenever multiple identical serial-less controllers match a serial-less binding.
- **FR-009**: For each actively matched slot binding, the Linux hub MUST read live physical controller events, normalize standard buttons, D-pad (hat or button form), analog triggers, and dual analog sticks (including axis calibration and standard vertical stick polarity) into the canonical gamepad input state, and transmit authenticated input frames to the gaming machine on input state changes plus periodic heartbeats while idle.
- **FR-010**: When a streaming physical controller disconnects, a slot is unassigned, a lease expires, or the hub service shuts down, the Linux hub MUST promptly transmit a disconnect frame that neutralizes the virtual slot on the gaming machine, without waiting for the dead-man timeout.
- **FR-011**: For each actively matched slot binding whose physical controller supports force-feedback rumble, the Linux hub MUST receive authenticated reverse rumble frames from the gaming machine, validate authenticity, session epoch, and monotonic sequence ordering, and actuate the physical controller's heavy and light vibration motors accordingly.
- **FR-012**: The Linux hub MUST automatically stop active physical controller vibration whenever zero-intensity rumble is received, a streaming session stops, a lease expires, or a peer is revoked, and MUST ignore rumble requests gracefully for controllers without haptic hardware.
- **FR-013**: The Linux hub MUST enforce mutual exclusion between gamepad streaming and raw USB pass-through export for the same physical USB controller: a physical controller actively leased for gamepad streaming MUST remain bound to its local operating-system input driver and MUST NOT be claimed for raw USB pass-through, and a controller actively attached by a raw USB pass-through client MUST NOT be disrupted by a gamepad slot binding until released.
- **FR-014**: The Linux hub MUST expose live gamepad sender status (discovered physical gamepads, active lease state, per-slot stream state, and packet/rumble counters) through the existing local status interface and remote metrics summary without ever logging or exposing session keys.
- **FR-015**: The Linux hub MUST support up to 4 concurrent physical controller streams simultaneously (Slots 1 to 4) with isolated failure boundaries so an error or unplug on one controller never interrupts the remaining active controllers.

### Key Entities *(include if feature involves data)*

- **Physical Gamepad**: A real wired USB or wireless Bluetooth game controller attached to the Linux hub, characterized by a device node path, hardware identity (`vid:pid`), optional unique identifier (USB serial number or Bluetooth address), human-readable name, transport type (USB or Bluetooth), axis calibration metadata, and force-feedback capability.
- **Gamepad Slot Lease**: An in-memory, monotonic-clock-bounded authorization granted by a single authenticated paired gaming machine specifying target streaming port, ephemeral 256-bit session key, configuration digest, lease expiry deadline, and 1 to 4 slot bindings.
- **Slot Binding**: An assignment pairing a virtual slot index (`1..4`), custom label, target profile, hardware identity (`vid:pid`), and optional unique identifier to a matched Physical Gamepad.
- **Controller Stream Session**: The live runtime session bridging one matched Physical Gamepad to one virtual slot on the leased gaming machine, owning a random per-session epoch, monotonic outbound input sequence counter, inbound rumble sequence tracking, and active motor rumble state.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: A user with an already-paired Linux hub and gaming machine can bind a connected USB or Bluetooth controller to a virtual slot and see live inputs in a gamepad tester in under 15 seconds with zero configuration edits on the Linux hub.
- **SC-002**: End-to-end controller input changes on a local network reach the gaming machine's virtual controller in under 10 milliseconds at 95th percentile, sustaining at least 250 Hz input updates per active controller across 4 concurrent controllers with zero dropped input state transitions under normal LAN conditions.
- **SC-003**: Rumble commands sent from the gaming machine actuate a rumble-capable physical controller on the Linux hub within 25 milliseconds, and vibration stops within 1 second of zero-rumble, controller release, lease expiry, or peer revocation in 100% of test cases.
- **SC-004**: On a symmetric Linux node acting as both hub and receiver with 4 locally mounted virtual gamepads, 0 locally created virtual gamepads are ever advertised as physical gamepads or re-streamed (0% loopback rate).
- **SC-005**: Unplugging and reconnecting a streamed controller recovers full input and rumble operation automatically within 3 seconds of reconnection without restarting either the Linux hub or the gaming machine service.
- **SC-006**: When a paired gaming machine disconnects abruptly without unbinding, the Linux hub automatically expires the lease, stops all vibration, and releases all controller claims within the configured lease lifetime (35 seconds default).

## Assumptions

- The existing paired-host trust model (certificate-pinned control channel established via local pairing code) and existing desktop persistent virtual gamepad slot UI/service are reused unchanged on the gaming machine side.
- Existing authenticated binary input and reverse rumble frame formats remain byte-for-byte compatible so a Linux hub can stream to both Windows and Linux gaming machines (including existing `v2.3.x` Windows clients).
- Bluetooth controller pairing with the Linux host OS itself is managed by the host's standard Bluetooth stack (`bluetoothctl` / OS tools) outside EtherBus; EtherBus discovers any controller once the OS exposes it as a local input device.
- A Linux hub, like an Android host, grants one active gamepad lease at a time. If another paired PC requests a non-empty lease, the hub returns `LEASE_BUSY` until the current lease expires, is cleared, or is revoked.
- Standard console-layout gamepads (Xbox 360/One/Series, 8BitDo XInput/DInput/Switch, PlayStation DualShock 4/DualSense, Nintendo Switch Pro, and generic standard gamepads) are in scope; specialized flight HOTAS/steering-wheel pedals with non-standard vendor-proprietary protocols remain served by raw USB pass-through.
