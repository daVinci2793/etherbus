# External & Internal Contracts: Spec 006 Linux Headless Gamepad Sender

---

## 1. TLS `3246` Control-Plane Commands (`HubControlPlaneServer`)

All commands below require an authenticated pinned-TLS session (`AUTH <token> <VERB> ...`) established via local pairing.

### 1a. `SET_GAMEPAD_SLOTS <json>` (New on Linux Hub; wire-identical to Android)

**Request**:
```text
AUTH <token> SET_GAMEPAD_SLOTS {"targetIp":"192.0.2.50","udpPort":3245,"keyBase64":"<44-char-base64-32B>","configHash":"<hex>","leaseTtlMs":35000,"bindings":[{"slotIndex":1,"hardwareId":"2dc8:3106","serial":null,"label":"Player 1","profile":"Xbox360"}]}
```
- **Destination IP security**: Linux Hub ignores `targetIp` for routing and sends UDP frames exclusively to the authenticated TLS socket's peer IP address.
- **Validation**:
  - `udpPort` must be `1..65535`.
  - `keyBase64` must decode to exactly `32` bytes (unless `bindings` is empty, in which case a `CLEAR` is accepted even without updating key).
  - `bindings.Length <= 4`, unique `slotIndex` in `1..4`, valid `vid:pid` `hardwareId`.
- **Responses**:
  - Success: `{"status":"OK","action":"RECONFIGURE"|"NOOP_RENEW"|"CLEAR","leaseTtlMs":35000,"matchedSlots":[1]}`
  - Contention (another paired peer owns an unexpired lease): `{"status":"LEASE_BUSY","message":"Another paired host holds an active gamepad lease."}`
  - Bad payload: `{"status":"INVALID_REQUEST","message":"..."}`

### 1b. `LIST` (Backwards-Compatible Extension)

Retains the existing `"devices"` array (USB/IP exported devices) unchanged for all `v2.3.x` clients, and appends an additive `"gamepads"` array listing discovered physical `evdev` gamepads:

```json
{
  "status": "OK",
  "devices": [
    {
      "busid": "1-1.3",
      "vid": "0403",
      "pid": "6001",
      "description": "FTDI-FT232R-UART",
      "kernelStatus": "Available",
      "activeRemoteIp": null
    }
  ],
  "gamepads": [
    {
      "deviceKey": "event5",
      "vid": "2dc8",
      "pid": "3106",
      "hardwareId": "2dc8:3106",
      "name": "8BitDo Ultimate 2C Wired Controller",
      "serial": "EB-TEST-0001",
      "transport": "usb",
      "supportsRumble": true,
      "usbBusId": "1-1.2"
    }
  ]
}
```

- **Windows client compatibility**: `UsbIpBackend.ParseControlApiDevices` continues parsing `"devices"` as before and also parses optional `"gamepads"` into `DiscoveredHost.Gamepads` (default empty for Android / older hosts), allowing `EtherBus.UI`'s Gamepads tab to list both USB and Bluetooth gamepads from paired Linux hubs!

### 1c. `METRICS` (Backwards-Compatible Extension)

Adds optional fields to `RemoteHostMetricsSummary` (defaulting to `0` on older hosts):
- `detectedGamepads` (`int`)
- `activeGamepadStreams` (`int`)
- `gamepadPacketsSent` (`long`)
- `gamepadRumbleFramesApplied` (`long`)

---

## 2. UDP `3245` Authenticated Wire Format (Unchanged from Spec 001)

- **Outbound (Linux Hub -> Gaming PC)**: 56-byte `GamepadUdpCodec.EncodeInputFrame` (`Magic = "EB"`, `Version = 0x01`, `MessageType = State (0x01) | Heartbeat (0x02) | Disconnect (0x03)`, `SlotIndex = 1..4`, random 64-bit `SessionEpoch`, strictly monotonic 32-bit `SequenceNumber`, `GamepadInputState`, 128-bit truncated HMAC-SHA256 tag).
- **Inbound (Gaming PC -> Linux Hub)**: 36-byte `GamepadUdpCodec.DecodeRumbleFrame` (`MessageType = Rumble (0x10)`, `SlotIndex`, `LargeMotor 0..255`, `SmallMotor 0..255`, `SessionEpoch`, `SequenceNumber`, 128-bit truncated HMAC-SHA256 tag) received on the same UDP socket used to send outbound input frames.
- **Cadence**:
  - Input frame sent immediately on every `EV_SYN`/`SYN_REPORT` state change.
  - Heartbeat frame sent every `100 ms` while idle (well inside the receiver's `200..5000 ms` dead-man timeout, default `500 ms`).
  - Disconnect frame sent immediately on physical unplug, slot clear, lease expiry, peer revocation, or daemon shutdown (3 redundant datagrams spaced 5 ms apart to tolerate single-packet UDP loss).

---

## 3. Local CLI & IPC Visibility (`etherbus-cli status`)

- `HubStatusSnapshot` adds:
  - `DetectedGamepads` (`IReadOnlyList<PhysicalGamepadSummary>`)
  - `GamepadLease` (`GamepadLeasePublicStatus?`: `Status`, `OwnerClientId`, `DestinationIp`, `ExpiresInSeconds`, `Slots[]`; never includes `keyBase64`!)
- `etherbus-cli status` (human-readable) displays a concise summary line when gamepads or a gamepad lease are present:
  - `Gamepads: 1 detected | Lease: Synced (1/1 streaming -> 192.0.2.50:3245)`
- `etherbus-cli status --json` includes full structured `detectedGamepads` and `gamepadLease` fields.

---

## 4. `usbip-host` Coexistence Contract (`IGamepadLeaseCoordinator`)

```csharp
public interface IGamepadLeaseCoordinator
{
    bool IsUsbDeviceClaimedByGamepadLease(string hardwareId, string? serialNumber);
}
```
- `HubHostWorker` consults `IsUsbDeviceClaimedByGamepadLease` during reconciliation:
  - If a physical USB device is **not** currently `Active` on `usbip-host` and returns `true`, `HubHostWorker` unbinds/skips `usbip-host` so the Linux kernel's native input driver (`xpad`/`hid-generic`/`hid-playstation`) owns it and exposes `/dev/input/event*`.
  - If a physical USB device **is** currently `Active` on `usbip-host`, `HubHostWorker` does not disturb the active raw USB/IP session; the gamepad slot stays in `BusyRawUsb` / `WaitingForController` until the raw USB/IP client detaches.
