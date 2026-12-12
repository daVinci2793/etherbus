# Phase 1 Contracts: Backend Interface, IPC Commands & Authenticated UDP Wire Format

## 1. Pluggable Backend Contract (`EtherBus.Core`)

```csharp
public interface IVirtualGamepadBackend : IAsyncDisposable
{
    string BackendName { get; }
    bool SupportsRumble { get; }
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
- `NullVirtualGamepadBackend` (deterministic unit testing)

## 2. Local IPC Commands (`\\.\pipe\EtherBus.Control.v1` / `/run/etherbus/control.sock`)

| Command | Payload | Response |
| --- | --- | --- |
| `GetGamepadSlots` | `null` | `IReadOnlyList<GamepadSlotStatus>` + active `BackendName` |
| `ConfigureGamepadSlots` | `{ slotCount: 0..4, slots: GamepadSlotConfig[] }` | Updated `IReadOnlyList<GamepadSlotStatus>` |
| `NeutralizeSlot` | `{ slotIndex: 1..4 }` | `{ ok: true }` |

## 3. Authenticated UDP Wire Format (Port `3245`, Little-Endian)

### Host -> Client Input Frame (56 bytes fixed)

| Offset | Size | Field |
| --- | --- | --- |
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
| --- | --- | --- |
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

## 4. Authoritative PC-to-Android Lease Provisioning (TLS Port `3246`)

To prevent split-brain configuration between the gaming PC and the Android TV host, the gaming PC (`EtherBus.Service`) is the **single source of truth** for virtual gamepad slot bindings, custom labels, emulated profiles, and the 32-byte HMAC shared key. Android holds bindings **in memory only** under a bounded lease.

- **Command**: `AUTH <credential> SET_GAMEPAD_SLOTS <json>\n`, sent only over certificate-pinned TLS after [local pairing](../../../docs/CONTROL-PAIRING.md). TCP `3241` retains read-only discovery.
- **Payload**:

  ```json
  {
    "targetIp": "10.10.10.50",
    "udpPort": 3245,
    "keyBase64": "<32-byte base64 HMAC key>",
    "configHash": "<sha256 hex digest>",
    "leaseTtlMs": 35000,
    "bindings": [
      { "slotIndex": 1, "hardwareId": "2dc8:310b", "label": "Purple Ultimate 2", "profile": "Xbox360" }
    ]
  }
  ```

- **Destination**: Android uses the authenticated TCP peer as the UDP destination; `targetIp` is retained in the client payload for compatibility and hashing.
- **Key Lifetime**: Each configured host receives an independent runtime key. Reconfiguration, process restart and pairing changes replace it. Slot-specific keys are accepted only during a current authenticated lease.
- **Push Cadence**: Sent immediately on service startup and `ConfigureGamepadSlots`, plus every **10 seconds** while at least one slot is bound. Recovery after a host restart begins at the next successful renewal.
- **Idempotency (`NOOP_RENEW`)**: If `configHash`, `targetIp`, and `udpPort` match Android's active lease, Android extends `leaseExpiresAtMs` without interrupting live USB interrupt streams.
- **Lease Expiry (`35s TTL`)**: If the gaming PC shuts down or `EtherBus.Service` stops renewing, Android expires the lease after 35s, cleanly releases all claimed USB interfaces so controllers return to native Shield control, and transitions the Android Gamepads tab to `PC Offline`.
- **Clock**: Android lease deadlines use elapsed realtime, including deep sleep.
  PC dead-man and packet-rate decisions use elapsed time; UTC timestamps are
  observation metadata. OS suspend acceptance remains separate.
