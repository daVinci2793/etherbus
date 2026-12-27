# Phase 1 Data Model: Persistent Virtual Gamepad Slots

All entities live as immutable `sealed record` types in `EtherBus.Core` (zero OS/UI dependencies).

## 1. Enums & Value Types

- **`VirtualGamepadProfile`**: `Xbox360`, `XboxOne`, `DualSense`, `SwitchPro`
- **`GamepadSlotState`**: `Unmounted`, `Idle`, `Active`, `Disconnected`, `Conflict`

## 2. Core Entities

### `GamepadSlotConfig`

Persisted inside `ServiceConfig` in the protected service state directory (`%ProgramData%\EtherBus` / `/var/lib/etherbus`) or the per-user portable/XDG state directory. Pairing credentials are stored separately.

- `SlotIndex` (`int`, 1..4)
- `Label` (`string`, 1..40 chars, e.g. `"Player 1 - Purple Ultimate 2"`)
- `Profile` (`VirtualGamepadProfile`, default `Xbox360`)
- `BoundHostIp` (`string?`, a validated host or IP)
- `BoundHardwareId` (`string?`, normalized `vid:pid` lowercase)
- `BoundSerial` (`string?`, optional USB serial for disambiguating identical models)
- `DeadManTimeoutMs` (`int`, 200..5000, default `500`)

### `GamepadSlotStatus`

Runtime snapshot returned by `GetGamepadSlots` in `GamepadSlotsResponse`.

- `Config` (`GamepadSlotConfig`)
- `State` (`GamepadSlotState`)
- `ObservedOsSlotIndex` (`int?`, backend-reported index; XInput `0..3` on Windows)
- `ConflictReason` (`string?`, populated when `State == Conflict`)
- `LastPacketUtc` (`DateTimeOffset?`, observation metadata; expiry uses private elapsed-time state)
- `PacketsPerSecond` (`double`)

### `GamepadInputState`

Pure normalized controller snapshot (platform-independent).

- `Buttons` (`uint`, standard bitmask: DPad, Start, Back, LS, RS, LB, RB, Guide, A, B, X, Y)
- `LeftTrigger` (`byte`, 0..255)
- `RightTrigger` (`byte`, 0..255)
- `LeftStickX` (`short`, -32768..32767)
- `LeftStickY` (`short`, -32768..32767)
- `RightStickX` (`short`, -32768..32767)
- `RightStickY` (`short`, -32768..32767)
- `Neutral` (`static readonly GamepadInputState`, all zeroes)

### `GamepadRumbleState`

- `SlotIndex` (`int`, 1..4)
- `LargeMotor` (`byte`, 0..255)
- `SmallMotor` (`byte`, 0..255)
- `TimestampUtc` (`DateTimeOffset`)

## 3. State Transitions (`GamepadSlotRouter` in `EtherBus.Core`)

```text
Unmounted --(Service Start / SlotCount >= N)--> Idle
Idle      --(Auth Frame Received)-------------> Active
Active    --(Explicit Disconnect / Timeout)---> Disconnected (emits Neutral + Zero Rumble)
Disconnected --(Auth Frame Received)----------> Active
Any       --(OS Slot Conflict Detected)-------> Conflict (visible warning in EtherBus.UI)
Any       --(SlotCount < N / Service Stop)----> Unmounted
```

## 4. Validation Rules

- `SlotIndex` MUST be in `1..4`.
- `DeadManTimeoutMs` MUST be in the range `200..5000`.
- `BoundHardwareId` (when non-null) MUST match `^[0-9a-f]{4}:[0-9a-f]{4}$`.
- No two slots may bind the exact same `(BoundHostIp, BoundHardwareId, BoundSerial)` tuple.
- Any `(BoundHostIp, BoundHardwareId)` bound to a persistent slot MUST be excluded from raw USB/IP auto-attach in `DeviceLifecycleEngine.Reconcile(...)`.
