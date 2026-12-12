# Feature Specification: Persistent Virtual Gamepad Slots

**Feature Branch**: `001-persistent-gamepad-slots`

**Created**: 2026-12-09

**Status**: Implemented with local regression coverage; current hardware and installation acceptance pending. Linux rumble is deferred. See [audit remediation](../../docs/AUDIT-REMEDIATION.md).

**Input**: User description: "Persistent virtual gamepad slots that remain mounted while the background service runs, allow deterministic Player 1 / Player 2 slot assignment and custom labels, and allow physical remote controllers to take over their assigned slot seamlessly across sleep/wake cycles without hotplug re-indexing."

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Stable Player Slot Ownership Across Sleep and Wake (Priority: P1)

A player keeps two wireless controllers docked near a living-room streaming box. Whenever the background service is running on the gaming computer, two virtual gamepads ("Player 1" and "Player 2") remain continuously present in the operating system and inside games. When either physical controller wakes up, sleeps, or reconnects after a brief drop, it seamlessly resumes driving its reserved virtual slot without unplugging the virtual gamepad, shifting player numbers, or requiring a game restart.

**Why this priority**: Eliminating mid-game player-slot reshuffling and sleep/wake disconnect breaks is the primary user pain point motivating this feature.

**Independent Test**: Start a two-player game, verify both virtual slots appear as Player 1 and Player 2, power off the Player 1 physical controller for 10 seconds, power it back on, and confirm Player 1 regains control of the exact same character without the game showing a disconnect dialog or moving the controller to Player 3.

**Acceptance Scenarios**:

1. **Given** the background service is running with 2 configured persistent slots and no physical controllers awake, **When** a game or emulator opens its controller configuration, **Then** both persistent slots ("Player 1" and "Player 2") are already visible and selectable.
2. **Given** physical controller A is bound to Slot 1 and actively controlling Player 1 in-game, **When** controller A goes to sleep and wakes back up 10 seconds later, **Then** Slot 1 remains mounted the entire time, neutralizes all inputs while asleep, and immediately resumes responding to controller A upon wake.
3. **Given** physical controller A is bound to Slot 1 and physical controller B is bound to Slot 2, **When** controller B wakes before controller A, **Then** controller B still controls Slot 2 and never takes over Slot 1.

---

### User Story 2 - Deterministic Slot Assignment & Custom Naming (Priority: P2)

A user opens the desktop app to configure how many persistent gamepad slots (0 to 4) should be mounted, give each slot a recognizable custom label (such as "Purple Ultimate 2 - P1" and "White Ultimate - P2"), choose a controller profile (such as standard Xbox-style or PlayStation-style), and bind each physical remote controller to a specific slot.

**Why this priority**: Players with multiple controllers need explicit, predictable control over which physical controller drives which player slot instead of relying on plug-in order.

**Independent Test**: Configure 2 slots with custom names, bind two physical controllers to Slot 1 and Slot 2, restart the background service, and verify both slot configurations and controller bindings persist and restore accurately.

**Acceptance Scenarios**:

1. **Given** two remote controllers are visible from a remote host, **When** the user assigns Controller A to Slot 1 and Controller B to Slot 2 and saves, **Then** those assignments persist across application closes and system reboots.
2. **Given** the user sets persistent slot count to 0, **When** the configuration is saved, **Then** all persistent virtual gamepads are cleanly unmounted and generic peripheral forwarding continues unaffected.
3. **Given** another physical or virtual controller already occupies an operating-system player slot before the service starts, **When** the user opens the desktop app, **Then** the app clearly warns of the slot conflict rather than silently misassigning players.

---

### User Story 3 - Force Feedback (Rumble) & Safe Disconnect Neutralization (Priority: P3)

**Platform scope**: rumble forwarding is implemented for the Windows HIDMaestro
backend. Linux uinput currently provides input only and exposes that capability
through IPC. Linux force-feedback support is deferred under T022; the rumble
acceptance scenarios below apply to a rumble-capable backend.

While playing, in-game rumble effects directed at a virtual slot are delivered back to the bound physical controller with no noticeable delay. If the remote host disconnects unexpectedly or the network drops mid-action, the virtual slot immediately returns all sticks, triggers, buttons, and vibration motors to neutral so characters do not spin out or run off cliffs.

**Why this priority**: Responsive rumble completes the native-controller feel, and automatic neutralization prevents stuck-input hazards during unexpected wireless drops.

**Independent Test**: Hold an analog stick at full deflection while triggering rumble, abruptly disconnect the remote host network, and verify both stick deflection and vibration motors return to zero within the configured safety window.

**Acceptance Scenarios**:

1. **Given** a game sends a rumble event to Slot 1 while Controller A is bound and active, **When** the event occurs, **Then** only Controller A vibrates (never Controller B).
2. **Given** Controller A is holding a directional input and network packets stop arriving, **When** the safety timeout elapses, **Then** Slot 1 returns all axes and buttons to neutral, stops all rumble motors, and displays a "Disconnected" status for Slot 1 in the desktop app.

---

### Edge Cases

- **Identical controllers without unique serial numbers**: If two connected controllers share the exact same hardware model ID and report no distinguishing serial number, the system MUST NOT silently guess their slot assignment; it MUST flag the ambiguity and let the user assign them explicitly.
- **Simultaneous generic forwarding conflict**: A physical controller actively bound to a persistent virtual gamepad slot MUST NOT also be simultaneously forwarded as a raw generic peripheral, preventing double-input on the same character.
- **Service crash or slot count change**: If the background service restarts or the user changes the number of configured slots, virtual slots may briefly reset; the desktop app MUST surface this state clearly rather than hiding it.
- **Unauthenticated network senders**: Any device on the local network that has not been explicitly paired MUST be unable to inject controller inputs or trigger rumble on any virtual slot.
- **TV remotes and non-gamepad input devices**: Living-room remote controls and phone companion remotes MUST be excluded from gamepad slot assignment.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST allow users to enable or disable Persistent Virtual Gamepad Slots independently from generic peripheral forwarding, with a configurable slot count from 0 to 4.
- **FR-002**: System MUST mount configured virtual gamepad slots at background-service startup and keep them continuously present while physical controllers sleep, dock, wake, or transiently disconnect.
- **FR-003**: Users MUST be able to assign a custom human-readable label and target controller profile to each persistent slot.
- **FR-004**: Users MUST be able to bind a specific remote physical controller to a specific persistent slot, and the system MUST persist those bindings across service restarts and reboots.
- **FR-005**: System MUST verify actual operating-system controller slot availability on startup and display a clear conflict warning when external controllers already occupy expected player indices.
- **FR-006**: System MUST prevent any physical controller bound to a persistent virtual slot from being simultaneously forwarded as a raw generic peripheral.
- **FR-007**: System MUST authenticate all remote controller input and rumble traffic between paired hosts and reject unauthenticated, replayed, or out-of-order messages.
- **FR-008**: System MUST neutralize all virtual slot inputs (buttons, triggers, analog sticks) and stop all rumble motors immediately on explicit disconnect or when remote updates cease for longer than a configurable safety timeout (default 500 ms).
- **FR-009**: System MUST route force-feedback rumble events exclusively to the authenticated physical controller currently driving the target slot, with automatic motor shutoff on disconnect or reassignment.
- **FR-010**: System MUST detect and surface ambiguous hardware identity when two identical controllers lack unique serial identifiers rather than silently binding the wrong player.
- **FR-011**: System MUST continue capturing bound physical controller input on the remote host even when a streaming client occupies the foreground display.
- **FR-012**: System MUST run without requiring paid or proprietary third-party virtual input drivers.

### Key Entities *(include if feature involves data)*

- **Virtual Gamepad Slot**: A persistent OS-facing controller endpoint characterized by Slot Index (1..4), Custom Label, Target Profile (e.g., Xbox-style, PlayStation-style), Active State (Idle, Active, Disconnected, Conflict), and Assigned Physical Controller Identity.
- **Physical Controller Identity**: A stable hardware reference consisting of Vendor/Product identifier, optional Serial Number, friendly hardware name, and source Host identifier.
- **Slot Binding Policy**: The persisted mapping linking a Physical Controller Identity to a specific Virtual Gamepad Slot Index and specifying its activation behavior.
- **Controller State Frame**: A timestamped/sequenced snapshot of digital buttons, analog triggers, and analog stick positions transmitted from a paired remote host to its bound slot.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Physical controller sleep/wake cycles restore full in-game control to the exact same player slot in under 2 seconds with zero virtual-device disconnect notifications in the running game.
- **SC-002**: In 100% of multi-controller launch tests (with no conflicting external controllers attached), bound controllers map to their assigned Player 1 and Player 2 slots regardless of which physical controller wakes first.
- **SC-003**: Unexpected remote disconnect neutralizes all virtual axes, buttons, and vibration motors within 600 ms of the last received update (at default 500 ms timeout), with zero stuck-input occurrences.
- **SC-004**: Users can configure slot count, labels, and controller bindings in under 2 minutes without editing configuration files manually.
- **SC-005**: 100% of unauthenticated or replayed network input packets are rejected without altering any virtual slot state.

## Assumptions

- Users operate on a local network (or private VPN) where remote hosts and desktop clients can exchange low-latency traffic.
- Generic peripheral forwarding (for non-gamepad devices such as 3D printers, storage, or cameras) remains available alongside Persistent Virtual Gamepad Slots.
- On hosts that also run a game-streaming server, users can disable the streaming server's built-in virtual gamepad creation when using EtherBus persistent slots to avoid duplicate controllers.
- Initial scope covers 0 to 4 persistent slots matching standard four-player local co-op conventions.
- Spec 001 physical USB-to-UDP capture on Android supports standard USB XInput controllers (`Class=255, Subclass=93, Protocol=1`, including wired Xbox 360, Xbox 360 wireless receivers, and compatible controllers in X-Input mode). Native USB decoders for DualSense/DS4, Switch Pro, and Xbox One GIP remain in Spec 002. Runtime-key provisioning uses paired TLS control as documented in the protocol contract.
