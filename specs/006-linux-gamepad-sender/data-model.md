# Data Model: Spec 006 Linux Headless Gamepad Sender

All domain records and state transitions live in `EtherBus.Core` (pure, deterministic, side-effect-free) following Constitution Article I.

---

## 1. Pure Domain Entities (`EtherBus.Core`)

### `EvdevAxisCalibration`
```csharp
public sealed record EvdevAxisCalibration(
    int Minimum,
    int Maximum,
    int Flat = 0,
    int Fuzz = 0);
```
- **Validation**: `Maximum > Minimum`; invalid/degenerate ranges fall back cleanly without divide-by-zero.

### `PhysicalGamepadTransport`
```csharp
public enum PhysicalGamepadTransport
{
    Unknown = 0,
    Usb = 1,
    Bluetooth = 2
}
```

### `PhysicalGamepadDescriptor`
Represents one validated, non-virtual physical game controller discovered on the Linux host.
- `DevicePath` (`string`): e.g., `"/dev/input/event5"`
- `DeviceKey` (`string`): stable node key, e.g., `"event5"`
- `HardwareId` (`string`): lowercase `"{vendor:x4}:{product:x4}"`
- `Name` (`string`): sanitized `EVIOCGNAME` display name (max 120 chars, control chars stripped)
- `SerialNumber` (`string?`): `EVIOCGUNIQ` (USB serial or Bluetooth MAC) or USB sysfs `serial` fallback; `null` if absent
- `Transport` (`PhysicalGamepadTransport`): derived from `InputId.BusType` (`0x03` -> `Usb`, `0x05` -> `Bluetooth`)
- `SupportsRumble` (`bool`): `true` when `FF_RUMBLE` (`0x50`) bit is set in `EVIOCGBIT(EV_FF)`
- `UsbBusId` (`string?`): physical USB bus ID (e.g., `"1-1.2"`) if USB-backed, else `null`
- `AxisCalibrations` (`IReadOnlyDictionary<ushort, EvdevAxisCalibration>`): queried `EVIOCGABS` bounds for present axes

### `GamepadSlotBindingSpec`
Mirrors Android `BoundGamepadSlotSpec` and the `bindings[]` element of `SET_GAMEPAD_SLOTS`.
- `SlotIndex` (`int`): `1..4`
- `HardwareId` (`string`): normalized lowercase `vid:pid`
- `Serial` (`string?`): optional trimmed unique identifier
- `Label` (`string`): `1..40` chars (defaults to `"Virtual Pad {SlotIndex}"`)
- `Profile` (`string`): `"Xbox360" | "XboxOne" | "DualSense" | "SwitchPro"` (defaults to `"Xbox360"`)

### `GamepadLeaseStatus` & `GamepadSlotStreamState`
```csharp
public enum GamepadLeaseStatus
{
    Idle = 0,
    Synced = 1,
    Expired = 2
}

public enum GamepadSlotStreamState
{
    WaitingForController = 0,
    Streaming = 1,
    Ambiguous = 2,
    BusyRawUsb = 3,
    Error = 4
}
```

### `GamepadSlotLeaseSummary` (immutable snapshot for CLI / IPC / telemetry)
- `SlotIndex` (`int`)
- `HardwareId` (`string`)
- `Serial` (`string?`)
- `Label` (`string`)
- `State` (`GamepadSlotStreamState`)
- `MatchedDeviceKey` (`string?`)
- `MatchedDeviceName` (`string?`)
- `SupportsRumble` (`bool`)
- `PacketsSent` (`long`)
- `RumbleFramesApplied` (`long`)
- `LastError` (`string?`)

### `GamepadLeaseSnapshot`
In-memory authoritative lease state held by `GamepadLeaseEngine` (never persisted to disk; timestamps are monotonic milliseconds):
- `Status` (`GamepadLeaseStatus`)
- `OwnerClientId` (`string?`)
- `DestinationIp` (`string?`): derived from authenticated TLS peer socket IP
- `UdpPort` (`int`): default `3245`, valid `1..65535`
- `ConfigHash` (`string`)
- `LeaseExpiresAtMs` (`long`): monotonic ms deadline
- `LastSyncedAtMs` (`long`): monotonic ms
- `Bindings` (`IReadOnlyList<GamepadSlotBindingSpec>`): sorted by `SlotIndex`

---

## 2. Pure State Machine Transitions (`GamepadLeaseEngine`)

1. **`ApplyLease(current, ownerClientId, destinationIp, udpPort, keyBytes, configHash, leaseTtlMs, bindings, nowMs)`**:
   - Validates `keyBytes.Length == 32`, `udpPort in 1..65535`, non-empty `ownerClientId` and `destinationIp`.
   - If `current.Status == Synced && nowMs < current.LeaseExpiresAtMs && !StringEquals(current.OwnerClientId, ownerClientId)`:
     - If `bindings.Count == 0`: return `Result.Fail("LEASE_BUSY", ...)` (a non-owner peer cannot clear another peer's active lease).
     - If `bindings.Count > 0`: return `Result.Fail("LEASE_BUSY", "Another paired host holds an active gamepad lease.")`.
   - If `bindings.Count == 0`: return `Clear` -> `Status = Idle`, clear owner/key/bindings.
   - Clamps `leaseTtlMs` to `[10_000, 120_000]` (default `35_000`).
   - If `current.Status == Synced && current.OwnerClientId == ownerClientId && current.DestinationIp == destinationIp && current.UdpPort == udpPort && !empty(configHash) && current.ConfigHash == configHash && FixedTimeEquals(currentKey, keyBytes)`:
     - Return `NoopRenew` (extends `LeaseExpiresAtMs = nowMs + clampedTtl` without disturbing live `evdev` streams!).
   - Otherwise: return `Reconfigure` with new `Synced` snapshot and updated runtime key.
2. **`TickExpiry(current, nowMs)`**:
   - If `Status == Synced && LeaseExpiresAtMs > 0 && nowMs >= LeaseExpiresAtMs`: transition to `Expired`, clear bindings & key, signal stream teardown.
3. **`RevokeOwner(current, clientId)`**:
   - If `Status == Synced && OwnerClientId == clientId`: transition to `Idle`, clear bindings & key, signal immediate stream + rumble teardown.
4. **`MatchControllers(bindings, discoveredGamepads)`**:
   - Pass 1 (serial-pinned bindings, sorted by `SlotIndex`): exact case-insensitive match on `(HardwareId, SerialNumber)`; claim `DeviceKey`.
   - Pass 2 (serial-less bindings, sorted by `SlotIndex`): filter unclaimed devices with matching `HardwareId`.
     - Exactly `1` candidate -> bind.
     - `> 1` candidates -> fail closed, add `SlotIndex` to `AmbiguousSlots`.
     - `0` candidates -> waiting (`WaitingForController`).

---

## 3. Pure Event Normalization (`LinuxEvdevGamepadMapper`)

Stateful per-stream pure mapper (deterministic, no OS calls, 100% unit-testable on Windows & Linux):
- Holds current button bitmask (`uint`), raw/calibrated stick and trigger values, hat state (`hatX`, `hatY`), and `Dirty` flag.
- `ApplyEvent(ushort type, ushort code, int value)` returns `GamepadInputState?`:
  - `EV_KEY`: updates button bitmask (or digital trigger fallback if `BTN_TL2`/`BTN_TR2` and no analog trigger calibrated). Marks `Dirty`.
  - `EV_ABS`: scales `value` via `EvdevAxisCalibration`, updates stick (inverting `ABS_Y`/`ABS_RY` from Linux top-down to XInput bottom-up), trigger, or hat D-pad bits. Marks `Dirty`.
  - `EV_SYN` (`SYN_REPORT`, `code == 0`): if `Dirty`, clears `Dirty` and returns current immutable `GamepadInputState`; otherwise returns `null`.
- `CurrentState`: returns current `GamepadInputState` for periodic idle heartbeats.
