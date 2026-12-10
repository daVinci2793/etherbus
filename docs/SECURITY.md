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

## 3. Trusted Installation Paths
- Production Windows Service binaries MUST be installed in ACL-protected `%ProgramFiles%\EtherBus\` with a quoted `binPath=`, never a user-writable directory.
