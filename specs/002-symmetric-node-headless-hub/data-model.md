# Data Model: Symmetric Node & Linux USB/IP Host (`002-symmetric-node-headless-hub`)

## 1. Core Enums & Caller Identity (`EtherBus.Core/HubDomainModels.cs`)

| Type / Field | Type | Constraints | Notes |
| --- | --- | --- | --- |
| `NodeRole` | `enum` | `Client`, `Host`, `Both` (default `Client`) | Absent `/etc/etherbus/hub.json` cleanly resolves to `Client` (`FR-001`). |
| `KernelDeviceStatus` | `enum` | `Available`, `Attaching`, `Active`, `Reclaiming`, `Error` | Reconciled against Linux `usbip_status` (`1=Available`, `2=Used`, `3=Error`) (`FR-006`). |
| `IpcPeerIdentity.IsAdmin` | `bool` | Derived strictly from kernel credentials (`Uid == 0` on Linux via `SO_PEERCRED`; Administrator token on Windows) | Required for host admin IPC commands; missing credentials fail closed (`FR-012`). |
| `IpcPeerIdentity.Uid` | `uint?` | Linux `SO_PEERCRED` peer UID (`null` on Windows) | Logged in operational audit trail (`FR-012`, `FR-015`). |
| `IpcPeerIdentity.Gid` | `uint?` | Linux `SO_PEERCRED` peer GID (`null` on Windows) | Verifies `etherbus` group membership (`FR-012`). |

## 2. `HubConfiguration` (`/etc/etherbus/hub.json` -> `EtherBus.Core/HubConfigModels.cs`)

| Field | Type | Constraints | Notes |
| --- | --- | --- | --- |
| `HubConfiguration.SchemaVersion` | `int` | MUST equal `1` | Fail-closed when file is present with unknown version (`FR-011`). |
| `HubConfiguration.Role` | `NodeRole` | Valid enum, default `Client` | Controls active workers (`FR-001`). |
| `HubConfiguration.BindAddresses` | `IReadOnlyList<string>` | Required non-empty when `Role` is `Host` or `Both`; valid non-wildcard IPv4 addresses only (rejects `0.0.0.0` and IPv6 in Spec 002) | Scopes `TCP 3240` and `TCP 3246` to explicit LAN/WireGuard interfaces (`FR-007`). |
| `HubConfiguration.TcpKeepAliveIdleSeconds` | `int` | Inclusive range `5..60`, default `10` | `TCP_KEEPIDLE` configured before `usbip_sockfd` handoff for silent-partition detection (`FR-006`). |
| `HubConfiguration.TcpKeepAliveIntervalSeconds` | `int` | Inclusive range `1..15`, default `3` | `TCP_KEEPINTVL` probe interval (`FR-006`). |
| `HubConfiguration.TcpKeepAliveRetryCount` | `int` | Inclusive range `2..10`, default `3` | `TCP_KEEPCNT` probe count (`FR-006`). |
| `HubConfiguration.ReclaimTimeoutSeconds` | `int` | Inclusive range `5..120`, default `15` | Monotonic deadline for post-disconnect `Reclaiming` -> `Available` before `Error` quarantine (`FR-006`). |
| `HubConfiguration.MaxBoundDevices` | `int` | Inclusive range `1..16`, default `16` | Enforces mainline Linux `usbip-host` `MAX_BUSID = 16` cap (`FR-002`). |
| `HubConfiguration.StaticPeers` | `IReadOnlyList<StaticPeerEntry>` | Non-null; each item's `StaticPeerEntry.Name` non-empty (max 64 chars) and `StaticPeerEntry.Host` valid IPv4 or hostname passing `ValidateHostAddress` (fixed `TCP 3246`/`3240`; IPv6 deferred) | Routed/WireGuard client peers (`FR-010`). |
| `HubConfiguration.AllowlistRules` | `IReadOnlyList<AllowlistRule>` | Non-null; unique `AllowlistRule.Id` (`^[a-zA-Z0-9._-]{1,64}$`) | Explicit default-deny device allowlist (`FR-004`, `FR-005`). |

## 3. `PhysicalUsbDevice` (`EtherBus.Core/HubDomainModels.cs`)

| Field | Type | Constraints | Notes |
| --- | --- | --- | --- |
| `PhysicalUsbDevice.BusId` | `string` | Validated by `DeviceLifecycleEngine.ValidateBusId` (e.g., `1-1.3`) | Transient kernel `usbip-host` bus ID (`FR-002`). |
| `PhysicalUsbDevice.CanonicalSysfsPath` | `string` | Non-empty absolute `/sys/...` path | Checked unconditionally for `/vhci_hcd.` exclusion (`FR-003`). |
| `PhysicalUsbDevice.ControllerPath` | `string` | Non-empty stable host-controller `sysfs` ancestor | Stable across controller bus-number reordering on reboot (`FR-005`). |
| `PhysicalUsbDevice.PortChain` | `string` | Non-empty downstream port chain after `<bus>-` (e.g., `1.3`) | Combined with `ControllerPath` for deterministic port pinning (`FR-005`). |
| `PhysicalUsbDevice.VendorId` | `string` | Lowercase 4-hex `^[0-9a-f]{4}$` | USB `idVendor` (`FR-005`). |
| `PhysicalUsbDevice.ProductId` | `string` | Lowercase 4-hex `^[0-9a-f]{4}$` | USB `idProduct` (`FR-005`). |
| `PhysicalUsbDevice.SerialNumber` | `string?` | Optional; trimmed max 128 chars | Nullable for adapters lacking unique serials (`FR-005`). |
| `PhysicalUsbDevice.DeviceClass` | `byte` | `0x00..0xFF` | `0x09` hubs always excluded (`FR-003`). |
| `PhysicalUsbDevice.InterfaceClasses` | `IReadOnlyList<byte>` | Non-null; each `0x00..0xFF` | Detects Mass Storage (`0x08`) on composite devices (`FR-004`). |
| `PhysicalUsbDevice.IsExcludedByInvariant` | `bool` | Derived purely: `CanonicalSysfsPath.Contains("/vhci_hcd.") || DeviceClass == 0x09` | Unconditionally blocks virtual imports and hubs (`FR-003`, `SC-002`). |

## 4. `AllowlistRule` (`EtherBus.Core/HubPolicyEngine.cs`)

| Field | Type | Constraints | Notes |
| --- | --- | --- | --- |
| `AllowlistRule.Id` | `string` | Required, unique, `^[a-zA-Z0-9._-]{1,64}$` | Referenced in operational logs and CLI (`FR-015`). |
| `AllowlistRule.ControllerPath` | `string?` | Optional; MUST be paired with `PortChain` | Stable controller ancestor (`FR-005`). |
| `AllowlistRule.PortChain` | `string?` | Optional `^[0-9]+(\.[0-9]+)*$`; MUST be paired with `ControllerPath` | Downstream port chain (`FR-005`). |
| `AllowlistRule.HardwareId` | `string?` | Optional `^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$` | Matches `VID:PID` (`FR-005`). |
| `AllowlistRule.SerialNumber` | `string?` | Optional; valid only when `HardwareId` is set | Disambiguates serialized dongles (`FR-005`). |
| `AllowlistRule.AllowMassStorage` | `bool` | Defaults to `false` | Must be `true` to allow any device/interface with USB class `0x08` (`FR-004`, `FR-005`). |
| `AllowlistRule.Label` | `string?` | Optional, max 64 printable chars | Friendly display label. |

*Constraint*: Every `AllowlistRule` MUST specify (`ControllerPath` + `PortChain`) or `HardwareId` (or both). Conflicting rules or ambiguous controller paths fail closed.

## 5. `KernelExportState` (`EtherBus.Core/HubKernelStateEngine.cs`)

| Field | Type | Constraints | Notes |
| --- | --- | --- | --- |
| `KernelExportState.BusId` | `string` | Validated `BusId` | Primary key per EtherBus-owned bound device (`FR-006`). |
| `KernelExportState.Status` | `KernelDeviceStatus` | Valid enum | Reconciled against `/sys/bus/usb/devices/<busid>/usbip_status` (`FR-006`). |
| `KernelExportState.ActiveRemoteIp` | `string?` | Optional raw IPv4 peer address from `TCP 3240` accept, or `"orphaned-kernel-session"` on startup | Honestly reports raw `TCP 3240` remote IP rather than claiming paired identity (`FR-007`). |
| `KernelExportState.StateEnteredMonotonicMs` | `long` | Monotonic milliseconds (`>= 0`, from `TimeProvider` / `Stopwatch`) | Immune to NTP/RTC jumps (`FR-006`). |
| `KernelExportState.LastError` | `string?` | Optional diagnostic string when `Status == Error` | Surfaced in CLI and logs (`FR-015`). |

### Kernel State Transitions
- Startup reconciliation: EtherBus clears stale `match_busid` entries for unallowed/absent devices; for active EtherBus-bound devices, kernel `1` -> `Available`, `2` -> `Reclaiming` (writes `-1`), `3` -> `Error`. Externally owned `match_busid` entries are logged and left untouched.
- Attach: `Available` -> `Attaching` -> (TCP keepalives applied + `usbip_sockfd` handoff + `OP_REP_IMPORT` per `T001` ordering) -> `Active`.
- Disconnect / Silent Partition / Admin Detach: `Active` -> `Reclaiming` -> polls `usbip_status`: enters `Available` ONLY when kernel reports `1`; enters `Error` quarantine if kernel reports `3` or monotonic `ReclaimTimeoutSeconds` expires.

## 6. `HubPairingCode` (`EtherBus.Core/HubPairingModels.cs`)

| Field | Type | Constraints | Notes |
| --- | --- | --- | --- |
| `HubPairingCode.CodeHash` | `string` | SHA-256 hex of CSPRNG 6-digit code (plaintext never persisted) | Compatible with `RemoteControlClient.PairAsync` (`FR-008`, `FR-009`). |
| `HubPairingCode.ExpiresAtMonotonicMs` | `long` | Monotonic deadline (default 120 s, max 300 s) | Single-use, concurrency-safe (`FR-009`). |
| `HubPairingCode.FailedAttempts` | `int` | `0..5`; code invalidated immediately on reaching `5` (`MaxFailedAttempts = 5`) | Matches Android 5-attempt brute-force lockout (`FR-009`, `SC-005`). |
