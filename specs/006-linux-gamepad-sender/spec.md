# Feature Specification: Linux Headless Gamepad Sender

**Feature Branch**: `006-linux-gamepad-sender`

**Created**: 2026-12-18

**Status**: Draft

**Input**: User description: "Bring Linux symmetric nodes (such as Raspberry Pi 4B) to full gamepad streaming feature parity with Android hosts: stream physical USB and Bluetooth gamepads connected to a Linux hub into persistent virtual gamepad slots on paired Windows or Linux gaming machines, including bidirectional force-feedback rumble, authoritative slot leases from the paired gaming machine, anti-loopback protection on symmetric nodes, and clean coexistence with raw USB device export."

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Stream Physical Controllers from a Linux Hub to a Gaming Machine (Priority: P1)

A player connects a wired USB or wireless Bluetooth gamepad to a headless Linux hub (such as a Raspberry Pi in the living room or at a desk) that is already paired with their Windows or Linux gaming machine. Using the existing persistent virtual gamepad slot configuration on their gaming machine, they bind that controller to a slot (Slots 1 to 4). Without editing controller maps or manually running per-game scripts on the Linux hub, button presses, D-pad input, analog triggers, and dual analog sticks immediately drive the persistent virtual controller on the gaming machine, even across controller unplug/replug or gaming machine restarts.

**Why this priority**: Streaming physical controller inputs from a Linux hub into persistent virtual gamepad slots is the core missing capability required for symmetric node parity with Android hosts.

**Independent Test**: Can be fully tested by pairing a Linux hub with a Windows or Linux gaming machine, assigning a connected wired or Bluetooth controller to Slot 1 on the gaming machine, and verifying that every standard button, D-pad direction, trigger range, and analog stick axis registers accurately in a gamepad tester on the gaming machine.

**Acceptance Scenarios**:

1. **Given** a Linux hub paired with a gaming machine and a physical gamepad connected to the hub, **When** the gaming machine assigns that controller to a virtual gamepad slot, **Then** the Linux hub accepts the authoritative slot assignment and begins streaming live controller input to that slot within 2 seconds.
2. **Given** an active streaming session on Slot 1, **When** the player moves analog sticks, pulls analog triggers, presses face/shoulder/stick/menu buttons, or uses the D-pad, **Then** the gaming machine's virtual controller reflects all inputs accurately with standard directional polarity and neutral resting state.
3. **Given** an active streaming session, **When** the physical controller is unplugged or powered off and later reconnected to the Linux hub, **Then** the Linux hub immediately signals neutral/disconnected state while absent and automatically resumes streaming to the same assigned slot upon reconnection.
4. **Given** a paired gaming machine running the existing desktop or headless client, **When** the gaming machine discovers available devices on the Linux hub, **Then** connected physical gamepads (both USB and Bluetooth) are visible for slot binding alongside eligible USB devices.

---

### User Story 2 - Bidirectional Force-Feedback Rumble Playback (Priority: P1)

While playing a game on the gaming machine with a controller bridged from a Linux hub, in-game haptic feedback (low-frequency heavy rumble and high-frequency light rumble) is transmitted back to the Linux hub and played on the physical controller's vibration motors. When the game stops rumbling, the controller disconnects, or the streaming lease ends, vibration stops promptly so a controller never gets stuck vibrating.

**Why this priority**: Force-feedback rumble is a core part of native controller parity with Android and direct-attached controllers; without clean haptic stop guarantees, bridged gameplay feels broken.

**Independent Test**: Can be fully tested by triggering distinct low-frequency and high-frequency rumble tests from the gaming machine while streaming from a rumble-capable controller on the Linux hub, verifying physical motor actuation and verifying vibration ceases when the test stops or the session is terminated.

**Acceptance Scenarios**:

1. **Given** an active controller stream with a rumble-capable physical gamepad on the Linux hub, **When** the gaming machine sends low-frequency and/or high-frequency rumble commands for that slot, **Then** the physical controller vibrates proportionally to the requested motor intensities.
2. **Given** a controller that is currently vibrating, **When** the gaming machine sends zero-intensity rumble, unassigns the slot, shuts down, or revokes pairing, **Then** the Linux hub stops vibration on the physical controller within 1 second.
3. **Given** a physical controller without force-feedback hardware, **When** the gaming machine sends rumble commands for its slot, **Then** input streaming continues uninterrupted without errors or dropped frames.

---

### User Story 3 - Multi-Controller Disambiguation, Anti-Loopback, and Raw USB Coexistence (Priority: P2)

A user runs a Linux node with multiple controllers (including identical models), runs a symmetric node acting as both hub and client, or mixes raw USB device sharing with persistent gamepad streaming on the same hub. The Linux hub deterministically binds controllers by hardware identity and unique identifier when present, refuses to guess when two identical serial-less controllers are ambiguous, never captures or re-exports locally mounted virtual controllers (preventing infinite feedback loops), and keeps raw USB export and gamepad streaming mutually exclusive for any given physical controller.

**Why this priority**: Prevents silent slot swapping in multiplayer setups, prevents catastrophic feedback loops on symmetric nodes, and avoids driver contention when users also share non-gamepad USB peripherals from the same hub.

**Independent Test**: Can be fully tested by (a) running a symmetric node with a locally mounted virtual controller and confirming it is excluded from gamepad sender discovery, (b) attaching two identical serial-less controllers to verify fail-closed ambiguity handling, and (c) verifying a controller claimed by a gamepad slot is not hijacked by raw USB pass-through.

**Acceptance Scenarios**:

1. **Given** two identical controllers with distinct unique identifiers (such as USB serial numbers or Bluetooth addresses) bound to Slots 1 and 2, **When** both controllers connect in any order, **Then** each controller always streams to its assigned slot.
2. **Given** two identical controllers with no unique identifier and a slot binding that specifies only hardware vendor/product identity, **When** both controllers are connected simultaneously, **Then** the Linux hub fails closed for the ambiguous identity rather than guessing which physical controller owns which slot.
3. **Given** a symmetric Linux node that has virtual gamepads mounted locally as a receiver, **When** the gamepad sender enumerates local input devices, **Then** all locally created virtual gamepads are strictly excluded and cannot be advertised or streamed.
4. **Given** a physical USB gamepad that is also matched by a raw USB export rule on the same Linux hub, **When** an active gamepad slot lease claims that controller (or while a raw USB client holds an active pass-through session on it), **Then** the two modes enforce mutual exclusion so neither mode disrupts an active session in the other.

---

### User Story 4 - Lease Expiry, Peer Revocation, and Operator Observability (Priority: P3)

Because the gaming machine is the single source of truth for slot bindings, the Linux hub holds gamepad slot assignments only in memory under a bounded, renewable lease. If the gaming machine goes offline, shuts down, or has its pairing revoked on the Linux hub, the hub stops streaming cleanly, releases all controller claims, and stops any active rumble. Operators can inspect active gamepad leases, detected physical controllers, and stream status through the existing Linux status interface and telemetry.

**Why this priority**: Keeps configuration split-brain impossible, ensures clean fail-safe release when a PC sleeps or loses network connectivity, and gives headless hub administrators clear diagnostic visibility.

**Acceptance Scenarios**:

1. **Given** an active gamepad lease on the Linux hub, **When** the gaming machine stops renewing the lease beyond the lease lifetime, **Then** the Linux hub expires the lease, stops all active controller streams and rumble, and transitions to idle without retaining stale bindings on disk.
2. **Given** an active gamepad lease from a paired gaming machine, **When** the gaming machine unpairs or an administrator revokes that peer on the Linux hub, **Then** the hub immediately invalidates the lease, stops streaming and rumble, and rejects further commands from that credential.
3. **Given** a running Linux hub with connected controllers and/or active leases, **When** an administrator checks local hub status or remote metrics, **Then** connected physical gamepads, active slot stream states, and lease health are accurately reported without exposing session keys.

---

### Edge Cases

- **Unsupported or non-gamepad input devices**: Keyboards, mice, touchpads, power buttons, accelerometers, and audio jack switches attached to the Linux hub MUST NOT be classified as gamepads or advertised for slot binding.
- **Controller axis range variation**: Different controller families report different raw axis bounds (such as unsigned `0..255` sticks/triggers, signed `-32768..32767` sticks, `0..1023` triggers, or missing analog triggers represented as digital buttons); all MUST normalize cleanly to the canonical trigger and stick ranges with resting centers producing near-zero output.
- **D-pad representation variation**: Controllers that report D-pad as digital directional buttons instead of a hat axis (or vice versa) MUST both map cleanly to the canonical D-pad state.
- **Unauthenticated or spoofed traffic**: Unauthenticated slot configuration commands, invalid session keys, tampered rumble frames, or rumble frames with stale session epochs or out-of-order sequences MUST be silently discarded or rejected without affecting active gameplay.
- **Multi-PC contention**: If a second paired gaming machine attempts to push conflicting gamepad slot assignments while another paired client holds an active lease, the hub MUST handle ownership deterministically and reject unauthorized takeover or clearly transition ownership only according to defined lease rules without interleaving two destinations on one controller.
- **Hub reboot or service restart**: Because gamepad slot leases are held in memory only, restarting the Linux hub service cleanly starts with zero active leases and recovers automatically on the gaming machine's next lease renewal cycle without manual intervention.
- **Read-only permission or busy input device**: If a controller input node cannot be opened or disconnects mid-read, only that controller's stream reports a clean error/waiting state; other active controller streams and raw USB exports continue uninterrupted.
- **Unattended wireless sleep**: When a Bluetooth controller enters idle sleep and later wakes up, the hub MUST emit a clean disconnect/neutral state on disappearance and automatically re-acquire the device upon wake without restarting the hub service.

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
- **FR-010**: When a streaming physical controller disconnects, a slot is unassigned, a lease expires, or the hub service shuts down, the Linux hub MUST transmit a clean disconnect frame to neutralize the virtual slot on the gaming machine promptly rather than waiting for dead-man timeout.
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
- Existing authenticated binary input and reverse rumble frame formats remain byte-for-byte compatible so a Linux hub can stream seamlessly to both Windows and Linux gaming machines (including existing `v2.3.x` Windows clients).
- Bluetooth controller pairing with the Linux host OS itself is managed by the host's standard Bluetooth stack (`bluetoothctl` / OS tools) outside EtherBus; EtherBus discovers any controller once the OS exposes it as a local input device.
- Only one paired gaming machine holds the active gamepad lease on a Linux hub at a time, matching existing Android host behavior; if a different authenticated peer sends a new non-empty lease while another peer's lease is active, the hub rejects the conflicting takeover with a clear busy error until the current lease expires, clears, or is revoked (avoiding silent controller hijacking between two PCs).
- Standard console-layout gamepads (Xbox 360/One/Series, 8BitDo XInput/DInput/Switch, PlayStation DualShock 4/DualSense, Nintendo Switch Pro, and generic standard gamepads) are in scope; specialized flight HOTAS/steering-wheel pedals with non-standard vendor-proprietary protocols remain served by raw USB pass-through.
