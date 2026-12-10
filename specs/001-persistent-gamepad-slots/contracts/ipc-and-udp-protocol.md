# Phase 1 Contracts: Backend Interface, IPC Commands & Authenticated UDP Wire Format

## 1. Pluggable Backend Contract (`EtherBus.Core`)

```csharp
public interface IVirtualGamepadBackend : IAsyncDisposable
{
    string BackendName { get; }
    Result<string> ProbeAvailability();
    Task<Result<int?>> MountSlotAsync(GamepadSlotConfig slot, CancellationToken ct);
    Task<Result<bool>> UnmountSlotAsync(int slotIndex, CancellationToken ct);
    ValueTask PushStateAsync(int slotIndex, GamepadInputState state, CancellationToken ct);
    event Action<GamepadRumbleState>? RumbleReceived;
}
```

Implementations:
- `HidMaestroBackend` (Windows UMDF2 primary)
- `LinuxUinputBackend` (Linux `/dev/uinput` primary)
- `ViGEmCompatBackend` (Windows detect-only optional fallback)
- `NullVirtualGamepadBackend` (deterministic unit testing)

## 2. Local IPC Commands (`\\.\pipe\EtherBus.Control.v1` / `/run/etherbus/control.sock`)

| Command | Payload | Response |
|---|---|---|
| `GetGamepadSlots` | `null` | `IReadOnlyList<GamepadSlotStatus>` + active `BackendName` |
| `ConfigureGamepadSlots` | `{ slotCount: 0..4, slots: GamepadSlotConfig[] }` | Updated `IReadOnlyList<GamepadSlotStatus>` |
| `NeutralizeSlot` | `{ slotIndex: 1..4 }` | `{ ok: true }` |

## 3. Authenticated UDP Wire Format (Port `3245`, Little-Endian)

### Host -> Client Input Frame (56 bytes fixed)
| Offset | Size | Field |
|---|---|---|
| 0 | 2 | Magic (`0x45 0x42` = `"EB"`) |
| 2 | 1 | Version (`0x01`) |
| 3 | 1 | MessageType (`0x01` = State, `0x02` = Heartbeat, `0x03` = Disconnect) |
| 4 | 1 | SlotIndex (`1..4`) |
| 5 | 3 | Reserved (`0x00`) |
| 8 | 8 | SessionEpoch (`ulong`, random per boot/pair) |
| 16 | 4 | SequenceNumber (`uint`, strictly monotonic within epoch) |
| 20 | 4 | Buttons (`uint`) |
| 24 | 2 | LeftTrigger (`byte`), RightTrigger (`byte`) |
| 26 | 8 | LX, LY, RX, RY (`short` x 4) |
| 34 | 6 | Reserved (`0x00`) |
| 40 | 16 | Truncated HMAC-SHA256 tag (128-bit) over bytes `0..39` using paired 256-bit key |

### Client -> Host Rumble Frame (36 bytes fixed)
| Offset | Size | Field |
|---|---|---|
| 0 | 2 | Magic (`0x45 0x42`) |
| 2 | 1 | Version (`0x01`) |
| 3 | 1 | MessageType (`0x10` = Rumble) |
| 4 | 1 | SlotIndex (`1..4`) |
| 5 | 1 | LargeMotor (`0..255`) |
| 6 | 1 | SmallMotor (`0..255`) |
| 7 | 1 | Reserved |
| 8 | 8 | SessionEpoch (`ulong`) |
| 16 | 4 | SequenceNumber (`uint`) |
| 20 | 16 | Truncated HMAC-SHA256 tag (128-bit) over bytes `0..19` |
