# EtherBus Security Model

## 1. Local IPC Hardening

- **Windows Named Pipe (`\\.\pipe\EtherBus.Control.v1`)**:
  - Created via `NamedPipeServerStreamAcl.Create` with `PipeOptions.FirstPipeInstance` on initial bind to prevent pipe squatting.
  - `LocalSystem` and `Administrators`: `FullControl`.
  - `INTERACTIVE` (`S-1-5-4`): `PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize` (`0x0012019B`), strictly excluding `PipeAccessRights.CreateNewInstance` (`0x00000004`), `Delete`, and `ChangePermissions`.
  - `NETWORK` (`S-1-5-2`): explicit `Deny FullControl` to block remote SMB named pipe access.
- **Linux Unix Domain Socket (`/run/etherbus/control.sock`)**:
  - Bound with mode `0660` (`rw-rw----`) for root/group access only.
- **Frame Bounds**: All IPC frames use a 4-byte little-endian length prefix capped at `256 KB` (`IpcConstants.MaxFrameBytes`) before allocation.

## 2. Input Validation & Fail-Closed Device Policies

- Host addresses and USB Bus IDs are strictly validated via compiled regex (`DeviceLifecycleEngine.ValidateHostAddress` / `ValidateBusId`) before any socket or process invocation, and `usbip` arguments are passed via `ProcessStartInfo.ArgumentList` (never shell-interpolated).
- Reconnect favorite resolution fails closed if an Android Bus ID is recycled by a different `VID:PID` (`HardwareId`) or if multiple identical devices make matching ambiguous.
- Android Adopted Storage / Mass Storage (`0x08`) devices are never auto-shared, never leaked in TCP `3241` `LIST`, and reject remote `BIND`.

## 3. Authenticated Gamepad UDP Transport (Port 3245)

- All 56-byte controller state frames and 36-byte reverse rumble frames are authenticated with 128-bit truncated **HMAC-SHA256** verified in constant time (`CryptographicOperations.FixedTimeEquals` / `MessageDigest.isEqual`) using a paired 256-bit key (`gamepad.key`).
- Per-session 64-bit epochs (with retired-epoch tracking) and monotonic 32-bit sequence numbers reject replayed and out-of-order packets.
- A 100 ms dead-man ticker neutralizes all axes/buttons and zeroes rumble motors if updates stop beyond `DeadManTimeoutMs` (default 500 ms).
- **Provisioning Scope Note**: In Spec 001, `SET_GAMEPAD_SLOTS` key provisioning travels over the LAN-gated TCP `3241` control channel (`isTrustedControlPeer`). Mutual-TLS (`RFC 8446`) encrypted key provisioning is tracked in Spec 002 (`002-symmetric-node-headless-hub`).

## 4. Trusted Installation Paths

- Production Windows Service binaries MUST be installed in ACL-protected `%ProgramFiles%\EtherBus\` with a quoted `binPath=`, never a user-writable directory.
