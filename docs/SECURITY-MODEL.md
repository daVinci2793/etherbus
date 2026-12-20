# EtherBus Security Model

## 1. Local IPC Hardening

- **Windows Named Pipe (`\\.\pipe\EtherBus.Control.v1`)**:
  - Created via `NamedPipeServerStreamAcl.Create` with `PipeOptions.FirstPipeInstance` on initial bind to prevent pipe squatting.
  - `LocalSystem` and `Administrators`: `FullControl`.
  - `INTERACTIVE` (`S-1-5-4`): `PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize` (`0x0012019B`), strictly excluding `PipeAccessRights.CreateNewInstance` (`0x00000004`), `Delete`, and `ChangePermissions`.
  - `NETWORK` (`S-1-5-2`): explicit `Deny FullControl` to block remote SMB named pipe access.
- **Linux Unix Domain Socket (`/run/etherbus/control.sock`)**:
  - Bound with mode `0660` (`rw-rw----`), owned by `root:etherbus`, with a traversable `0750` runtime directory.
  - `SO_PEERCRED` and `SO_PEERGROUPS` enforce connection-time UID/group authorization, including supplementary membership. Per-user servers accept their own UID.
  - Health-check clients verify the server UID. A process lock protects endpoint ownership.
- **Frame Bounds**: All IPC frames use a 4-byte little-endian length prefix capped at `256 KB` (`IpcConstants.MaxFrameBytes`) before allocation.
- **Client Bounds**: Eight IPC clients, 15-second idle/frame reads, and five-second response writes.

## 2. Input Validation & Fail-Closed Device Policies

- Host addresses and USB Bus IDs are strictly validated via compiled regex (`DeviceLifecycleEngine.ValidateHostAddress` / `ValidateBusId`) before any socket or process invocation, and `usbip` arguments are passed via `ProcessStartInfo.ArgumentList` (never shell-interpolated).
- Reconnect favorite resolution fails closed if an Android Bus ID is recycled by a different `VID:PID` (`HardwareId`) or if multiple identical devices make matching ambiguous.
- Android Adopted Storage / Mass Storage (`0x08`) devices require explicit local approval for each attachment. Unapproved storage is excluded from listings and remote `BIND`; detach, identity changes, and unshare revoke approval.
- TCP `3241` is read-only discovery (client `LIST` reads are bounded to 64 KiB, and Android UDP `3241` discovery honors explicit bind addresses when configured). TLS control on TCP `3246` requires pairing
  for mutations and retains the private-LAN/tunnel restriction on Android. The Linux Hub
  checks the source address of every `3240` and `3246` connection against
  `allowedClientCidrs` in `hub.json`: a configured list is enforced, and without one
  sources outside the private ranges are accepted and logged as warnings. Android logs
  USB/IP clients outside the private ranges. Interface-aware firewall rules remain the
  access boundary for the unauthenticated USB/IP data plane. Android listeners
  share 32 client permits, 8 KiB requests and a 2.5-second deadline covering
  handshake, request and response; Linux Hub listeners enforce 32 concurrent
  TLS `3246` clients and 16 concurrent USB/IP `3240` clients with bounded
  handshake deadlines.
- USB/IP has a 16-client cap, 5-second partial-frame deadlines, bounded control
  queues, and an 8 MiB in-flight data-URB payload budget per session. Control work
  has a separate 32-entry queue and a 65535-byte transfer limit.

## 3. Authenticated Gamepad UDP Transport (Port 3245)

- All 56-byte controller state frames and 36-byte reverse rumble frames use
  constant-time verification of 128-bit truncated **HMAC-SHA256**. Independent
  256-bit runtime keys are provisioned to each host over pinned TLS; `gamepad.key`
  is the protected local master, rather than the transmitted transport key.
- Per-session 64-bit epochs (with retired-epoch tracking) and monotonic 32-bit sequence numbers reject replayed and out-of-order packets.
- A 100 ms dead-man ticker neutralizes all axes/buttons and zeroes rumble motors if updates stop beyond `DeadManTimeoutMs` (default 500 ms).
- Keys rotate on service start, reconfiguration and pairing changes, so captured
  packets cannot cross those boundaries. Slot-specific keys isolate hosts.
  Authentication rejection removes affected keys; network failures retain at
  most the current 35-second monotonic lease.
- [Control pairing](CONTROL-PAIRING.md) documents fingerprint confirmation,
  private credentials, revocation and upgrade behavior. UDP payloads remain
  visible to network observers. Standard USB/IP exports remain accessible to
  reachable peers until sharing is withdrawn on Android.

## 4. Trusted Installation Paths

- Production Windows Service binaries MUST be installed in ACL-protected `%ProgramFiles%\EtherBus\` with a quoted `binPath=`, never a user-writable directory.
- Installed Windows Service state, `gamepad.key` and `controllers.json` live in `%ProgramData%\EtherBus\`, protected for `SYSTEM` and `Administrators`. Portable and console runs use the current user's `%LocalAppData%\EtherBus\` and do not import machine-service state.
- Linux mutable state and keys use `$STATE_DIRECTORY` or `/var/lib/etherbus`, with
  `0700` directories and `0600` files. [Migration and access policy](LINUX.md)
  preserve the existing key before worker startup.
- Release builds load HIDMaestro only from installation paths and verify its
  pinned SHA-256 before loading. Developer paths are compiled only in Debug.
  XInput native imports are restricted to System32.
- The virtual gamepad driver and its signing certificate are installed by the
  elevated Windows installer (`--install-driver`). At runtime the service installs the
  driver only for `ConfigureGamepadSlots` requests from an elevated Administrator pipe
  client. Standard requests, service startup and host-migration remounts use an
  installed driver and report `DRIVER_INSTALL_ADMIN_REQUIRED` on the slot when it is
  missing.
- Android release downloads accept asset names matching
  `[A-Za-z0-9][A-Za-z0-9._-]*.apk`, resolve them inside the updater cache directory,
  and enforce a 256 MiB APK limit and a 64 KiB checksum limit before verifying SHA-256.
  The boot and USB-attach receivers are not exported; they receive system broadcasts only.
- A Hub whose `hub-peers.json` cannot be read answers authenticated requests with
  `HUB_STATE_ERROR`. Clients keep their stored pairing and report the error, so a damaged
  host file never causes tokens to be discarded. Peer enrollment and revocation write the
  peers file first and update memory afterwards.
