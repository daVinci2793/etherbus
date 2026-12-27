# Quickstart Validation Guide: Persistent Virtual Gamepad Slots

## Prerequisites

- Windows 11 with `EtherBusService` and the `HIDMaestro` UMDF2 backend installed, or Linux with `/dev/uinput` write access.
- An Android TV box or Shield [paired with the PC](../../docs/CONTROL-PAIRING.md). If you stream the game, disable Moonlight's Xbox USB driver on Android and set `controller = disabled` in Sunshine so only EtherBus forwards the controllers.
- Two physical controllers (e.g., Purple 8BitDo Ultimate 2 `2dc8:310b` and White 8BitDo Ultimate Wireless `2dc8:3106`).

## Validation Scenarios

### 1. Deterministic Unit & Protocol Verification

```powershell
.\dev.ps1 win-test
```

Expected: All `GamepadSlotRouter`, `GamepadUdpCodec` (HMAC verification, replay rejection, out-of-order drop), and dead-man neutralizer tests pass with 0 failures.

### 2. Persistent Slot Mount & Wake Order Independence (SC-001, SC-002)

1. Configure 2 slots in `EtherBus.UI` -> **Gamepads**: Slot 1 = `2dc8:310b` ("Purple P1"), Slot 2 = `2dc8:3106` ("White P2").
2. Keep both physical controllers asleep; open `joy.cpl` (Windows) or `jstest` (Linux) and verify both virtual controllers are already mounted.
3. Wake **White P2 first**, then **Purple P1**; confirm White drives Slot 2 and Purple drives Slot 1.
4. Power off Purple P1 for 10 seconds mid-game, power it back on; confirm zero OS disconnect chime and full control resumes in < 2 seconds on Player 1.

### 3. Dead-Man Safety & Auth Rejection (SC-003, SC-005)

1. Hold Left Stick full right on Slot 1, then stop the Android server or unplug Shield Ethernet; confirm Slot 1 returns to neutral within 600 ms and UI shows `Disconnected`.
2. Send an unsigned UDP packet to port `3245`; confirm it is dropped with zero slot mutation.
