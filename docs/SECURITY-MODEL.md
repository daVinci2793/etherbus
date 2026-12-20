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
- **Server identity (Windows clients)**: The pipe name is claimable by any local process while the service is stopped, so Windows pipe clients (the UI, `--health-check`, `--list-paired` and the other control commands) verify the process behind the connected pipe before sending any frame. `GetNamedPipeServerProcessId` yields the server PID, and `PipeServerTrustPolicy` trusts it when it equals the PID the Service Control Manager reports for `EtherBusService`. When the service is not running, the server must be the ephemeral sidecar the UI launched, or, when the client owns no sidecar, a process whose token user equals the client's user. Any other server, or any failure to establish identity, ends the call with `PIPE_SERVER_UNTRUSTED` and no request bytes are sent.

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

### 2.1 Android per-port trust

| Port | Protocol | Trust enforced by the Android app |
| --- | --- | --- |
| TCP `3240` (default, configurable) | USB/IP | None. Any reachable peer can request `DEVLIST` and import any exported device. |
| TCP `3241` | Plain control | Read-only `LIST` and `STATUS`. Every other command is refused with `TLS_REQUIRED`. |
| TCP `3246` | TLS control | `LIST` and `STATUS` are public. `PAIR` needs a private-range peer and a valid pairing code. Other mutations (`UNPAIR`, `BIND`, `UNBIND`, `SET_POLICY`, `SET_GAMEPAD_SLOTS`) need a private-range peer and a paired token. |

- The USB/IP listener has no authentication. The accept loop only logs a warning when
  the peer is outside loopback, link-local, RFC1918, CGNAT (`100.64.0.0/10`) or
  IPv6 unique-local ranges, and still serves the connection. This private-address
  check is advisory logging, not authentication. Export policy and Mass Storage
  approval still limit which devices can be imported, and each device accepts one
  importer at a time.
- `LIST` and `STATUS` are public by design and disclose the exported device list
  and server status to any reachable peer, on both `3241` and `3246`.
- Accepted risk: while sharing is active, any peer that can reach TCP `3240` can
  import a shared USB device. The required boundary is a LAN firewall, a VPN or
  tunnel that limits who can reach the port, or sharing withdrawn on the Android
  device when the network is not trusted.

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
- Installed Windows Service state, `gamepad.key` and `controllers.json` live in `%ProgramData%\EtherBus\`, protected for `SYSTEM` and `Administrators`. Portable and console runs use the current user's `%LocalAppData%\EtherBus\` and do not import machine-service state. The directory is opened with `FILE_FLAG_OPEN_REPARSE_POINT`, rejected when it is a junction, symlink or file, and its owner and protected DACL are applied through that same handle, so a redirected path can never receive the ACL change.
- The installer registers the service with `SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO` (`ServicePrivilegePolicy.RequiredPrivileges`), so the `LocalSystem` token holds eleven named privileges (`SeChangeNotify`, `SeCreateGlobal`, `SeImpersonate`, `SeLoadDriver`, `SeBackup`, `SeRestore`, `SeTakeOwnership`, `SeSecurity`, `SeIncreaseQuota`, `SeIncreaseBasePriority`, `SeIncreaseWorkingSet`) instead of the full set. `SeTcb`, `SeDebug`, `SeAssignPrimaryToken` and `SeCreateToken` are absent. The service logs its effective token privileges at startup (event 1006), and the MSI rollback snapshot restores the previous setting.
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
- Android Gradle dependencies are pinned by SHA-256 in `android/gradle/verification-metadata.xml`,
  and Gradle fails the build on any artifact that does not match. After changing a dependency,
  plugin or Gradle version, regenerate it from `android/` with
  `gradlew --write-verification-metadata sha256 help spotlessCheck :core:test :app:testDebugUnitTest :app:assembleDebug :app:assembleDebugAndroidTest :app:lintDebug assembleRelease --no-daemon --no-build-cache --no-configuration-cache --continue`
  and review the diff before committing.
- Before launching the system installer, the Android updater compares the SHA-256 of the
  signing certificates of the downloaded APK with those of the installed app (API 28+, using
  the signing certificate history so key rotation lineages overlap). It deletes the file and
  refuses on a mismatch or when the APK cannot be parsed. API 26-27 rely on the platform
  installer's same-signer check.
- A Hub whose `hub-peers.json` cannot be read answers authenticated requests with
  `HUB_STATE_ERROR`. Clients keep their stored pairing and report the error, so a damaged
  host file never causes tokens to be discarded. Peer enrollment and revocation write the
  peers file first and update memory afterwards.
