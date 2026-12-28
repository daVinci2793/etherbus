# EtherBus Security Model

## 1. Local IPC Hardening

- **Windows Named Pipe (`\\.\pipe\EtherBus.Control.v1`)**:
  - The service passes `PipeOptions.FirstPipeInstance` to `NamedPipeServerStreamAcl.Create` on the initial bind. If another process already owns the name, creation fails. Clients verify the server independently before sending a request (see **Server identity** below).
  - `LocalSystem` and `Administrators`: `FullControl`.
  - `INTERACTIVE` (`S-1-5-4`): `PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize` (`0x0012019B`). The grant strictly excludes `PipeAccessRights.CreateNewInstance` (`0x00000004`), `Delete` and `ChangePermissions`.
  - `NETWORK` (`S-1-5-2`): an explicit `Deny FullControl` entry blocks remote SMB named pipe access.
- **Linux Unix Domain Socket (`/run/etherbus/control.sock`)**:
  - Bound with mode `0660` (`rw-rw----`) and owned by `root:etherbus`, inside a traversable `0750` runtime directory.
  - `SO_PEERCRED` and `SO_PEERGROUPS` enforce UID and group authorization at connection time, including supplementary group membership. A per-user server accepts its own UID.
  - Health-check clients verify the server's UID. A process lock protects ownership of the socket endpoint.
- **Frame Bounds**: Every IPC frame starts with a 4-byte little-endian length prefix. The reader rejects any length above `256 KB` (`IpcConstants.MaxFrameBytes`) before it allocates a buffer.
- **Client Bounds**: The listener serves at most eight IPC clients at once. Idle and frame reads time out after 15 seconds, and response writes after five.
- **Server identity (Windows clients)**: Another process can claim the pipe name while the service is stopped. Before the UI, `--health-check`, `--list-paired`, or any other control command sends a frame, `PipeServerTrustPolicy` compares the PID from `GetNamedPipeServerProcessId` with the PID the Service Control Manager reports for `EtherBusService`. If the service is stopped, the UI checks for the ephemeral sidecar it launched. A client without a sidecar accepts only a process whose token user matches its own. A mismatch or failed lookup ends the call with `PIPE_SERVER_UNTRUSTED` before any request bytes are sent.

## 2. Input Validation & Fail-Closed Device Policies

- Compiled regular expressions (`DeviceLifecycleEngine.ValidateHostAddress` / `ValidateBusId`) strictly validate host addresses and USB Bus IDs before any socket or process invocation. `usbip` arguments are passed through `ProcessStartInfo.ArgumentList` and are never interpolated by a shell.
- Reconnect favorite resolution fails closed in two cases: Android has recycled a Bus ID for a different `VID:PID` (`HardwareId`), or multiple identical devices make the match ambiguous.
- Android Adopted Storage / Mass Storage (`0x08`) devices require explicit local approval for each attachment. Unapproved storage is excluded from listings and from remote `BIND`. Detaching, identity changes and unsharing all revoke approval.
- TCP `3241` serves read-only discovery. Client `LIST` reads are bounded to 64 KiB, and Android UDP `3241` discovery honors explicit bind addresses when they are configured.
- TLS control on TCP `3246` requires pairing for mutations. On Android, mutations must also pass the private-LAN/tunnel source restriction.
- A Linux hub with a nonempty `allowedClientCidrs` list in `hub.json` accepts connections on TCP `3240` and `3246` only from listed addresses or subnets. With an empty or omitted list, it accepts all sources and logs a warning for addresses outside the private ranges.
- Android logs a warning for USB/IP clients outside the private ranges but still accepts the connection. Use interface-aware firewall rules to limit access.
- Android's control listeners share 32 client permits, 8 KiB requests and a 2.5-second deadline covering handshake, request and response. Linux hub listeners enforce limits of 32 concurrent TLS `3246` clients and 16 concurrent USB/IP `3240` clients, with bounded handshake deadlines.
- Android's userspace USB/IP server enforces a 16-client cap, 5-second partial-frame deadlines, bounded control queues, and an 8 MiB in-flight data-URB payload budget per session. Control work has a separate 32-entry queue and a 65535-byte transfer limit. (On Linux, `EtherBus.Service` hands the accepted `TCP 3240` socket directly to the kernel `usbip-host` driver.)

### 2.1 Android per-port trust

| Port | Protocol | Trust enforced by the Android app |
| --- | --- | --- |
| TCP `3240` (default, configurable) | USB/IP | None. Any reachable peer can request `DEVLIST` and import any exported device. |
| TCP `3241` | Plain control | Read-only `LIST` and `STATUS`. Every other command is refused with `TLS_REQUIRED`. |
| TCP `3246` | TLS control | `LIST` and `STATUS` are public. `PAIR` needs a private-range peer and a valid pairing code. Other commands (`VERIFY`, `METRICS`, `UNPAIR`, `BIND`, `UNBIND`, `SET_POLICY`, `SET_GAMEPAD_SLOTS`) need a private-range peer and a paired token. |

- The USB/IP listener has no authentication. When a peer is outside the loopback, link-local, RFC1918, CGNAT (`100.64.0.0/10`) or IPv6 unique-local ranges, the accept loop only logs a warning and still serves the connection. This private-address check is advisory logging, not authentication. Export policy and Mass Storage approval still limit which devices can be imported, and each device accepts one importer at a time.
- `LIST` and `STATUS` are public by design on both `3241` and `3246`. Any reachable peer can read the exported device list and server status through them.
- Accepted risk: while sharing is active, any peer that can reach TCP `3240` can import a shared USB device. The required boundary is a LAN firewall, a VPN or tunnel that limits who can reach the port, or sharing withdrawn on the Android device when the network is not trusted.

## 3. Authenticated Gamepad UDP Transport (Port 3245)

- Every 56-byte controller state frame and 36-byte reverse rumble frame carries an **HMAC-SHA256** tag truncated to 128 bits, which the receiver verifies in constant time. Each host gets its own independent 256-bit runtime key over pinned TLS. `gamepad.key` is the protected local master, not the transmitted transport key.
- The receiver tracks active and retired 64-bit session epochs and checks monotonic 32-bit sequence numbers to reject replayed or out-of-order packets.
- A dead-man ticker checks every 100 ms. If updates stop for longer than `DeadManTimeoutMs` (default 500 ms), it neutralizes all axes and buttons and zeroes the rumble motors.
- Keys rotate on service start, reconfiguration and pairing changes, so a captured packet cannot be replayed across those boundaries. Slot-specific keys isolate hosts. Invalid UDP HMAC frames are dropped without affecting the active session; a TLS `3246` control-plane authorization rejection (such as a revoked pairing token) removes the affected host's keys immediately. After a network failure, keys last at most until the current 35-second monotonic lease ends.
- [Control pairing](CONTROL-PAIRING.md) documents fingerprint confirmation, private credentials, revocation and upgrade behavior. UDP payloads are authenticated but not encrypted, so network observers can read them. Standard USB/IP exports stay accessible to reachable peers until sharing is withdrawn on Android.

## 4. Trusted Installation Paths

- Production Windows Service binaries MUST be installed in ACL-protected `%ProgramFiles%\EtherBus\` with a quoted `binPath=`, never in a user-writable directory.
- The installed Windows Service keeps its state, `gamepad.key` and `controllers.json` in `%ProgramData%\EtherBus\`, which is protected for `SYSTEM` and `Administrators`. Portable and console runs use the current user's `%LocalAppData%\EtherBus\` and do not import machine-service state. The machine state directory is opened with `FILE_FLAG_OPEN_REPARSE_POINT` and rejected if it is a junction, symlink or file. Its owner and protected DACL are then applied through that same handle, so a redirected path can never receive the ACL change.
- The installer registers the service with `SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO` (`ServicePrivilegePolicy.RequiredPrivileges`). As a result, the `LocalSystem` token holds only eleven named privileges: `SeChangeNotify`, `SeCreateGlobal`, `SeImpersonate`, `SeLoadDriver`, `SeBackup`, `SeRestore`, `SeTakeOwnership`, `SeSecurity`, `SeIncreaseQuota`, `SeIncreaseBasePriority` and `SeIncreaseWorkingSet`. `SeTcb`, `SeDebug`, `SeAssignPrimaryToken` and `SeCreateToken` are absent. The service logs its effective token privileges at startup (event 1006), and the MSI rollback snapshot restores the previous setting.
- Linux mutable state and keys live in `$STATE_DIRECTORY` or `/var/lib/etherbus`, with `0700` directories and `0600` files. The [migration and access policy](LINUX.md) preserve the existing key before the worker starts.
- Release builds load HIDMaestro only from installation paths and verify its pinned SHA-256 before loading it. Developer paths are compiled into Debug builds only. XInput native imports are restricted to System32.
- The elevated Windows installer (`--install-driver`) installs the Microsoft WHQL-signed `usbip-win2` kernel drivers (`usbip2_ude` and `usbip2_filter`) alongside HIDMaestro's self-signed UMDF2 virtual gamepad driver and adds HIDMaestro's self-signed signing certificate to the Windows certificate store. Uninstalling EtherBus preserves installed driver packages; see [Packaging](PACKAGING.md#windows-lifecycle) for driver removal. At runtime, the service installs the HIDMaestro driver only for `ConfigureGamepadSlots` requests from an elevated Administrator pipe client. Standard requests, service startup and host-migration remounts need an already installed driver; when it is missing, they report `DRIVER_INSTALL_ADMIN_REQUIRED` on the slot.
- The Android updater accepts release asset names matching `[A-Za-z0-9][A-Za-z0-9._-]*.apk` and resolves them inside its cache directory. Before it verifies SHA-256, the updater caps the APK at 256 MiB and the checksum at 64 KiB. The boot and USB-attach receivers are not exported, so they accept only system broadcasts.
- Android Gradle dependencies are pinned by SHA-256 in `android/gradle/verification-metadata.xml`, and Gradle fails the build on any artifact that does not match. Maintainers regenerate this file with `gradlew --write-verification-metadata sha256` across all Gradle tasks after updating dependencies or plugins, and review the diff before committing.
- On API 28+, the Android updater compares the SHA-256 of the downloaded APK's signing certificates with those of the installed app before it launches the system installer. It uses the signing certificate history, so key rotation lineages overlap. On a mismatch, or when the APK cannot be parsed, it deletes the file and refuses to continue. API 26-27 rely on the platform installer's same-signer check.
- A Linux hub that cannot read its `hub-peers.json` answers authenticated requests with `HUB_STATE_ERROR`. Clients keep their stored pairing and report the error, so a damaged host file never causes tokens to be discarded. Peer enrollment and revocation write the peers file first and update memory afterwards.
