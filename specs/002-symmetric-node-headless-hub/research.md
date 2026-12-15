# Phase 0 Research: Symmetric Node & Linux USB/IP Host (`002-symmetric-node-headless-hub`)

**Date**: 2026-12-14
**Status**: Complete (Verified against codebase + Linux 6.12 `stub_dev.c`/`stub_main.c` + pass-2 cold-read audit)

## 1. Mainline Linux `usbip-host` Realities (`stub_dev.c` & `stub_main.c`, Linux 6.1–6.12)

- **Decision**: Implement an in-process Linux USB/IP v1.1.1 (`0x0111`) listener inside `EtherBus.Service` handing accepted TCP socket fds to `/sys/bus/usb/devices/<busid>/usbip_sockfd` (no user-space URB relay), preceded by an empirical Phase 1 Linux VM spike (`T001`).
- **Verified Primary-Source Constraints**:
  1. **`MAX_BUSID 16` hard limit** (`drivers/usb/usbip/stub_main.c`): Mainline Linux `usbip-host` holds at most `16` entries in `match_busid`. EtherBus enforces `MaxBoundDevices <= 16` and reads existing `match_busid` entries to avoid overwriting externally bound devices.
  2. **Stale `match_busid` device-swap hazard (`B4`)**: Linux retains bus IDs registered in `/sys/bus/usb/drivers/usbip-host/match_busid` and auto-probes any new device plugged into that bus ID. If an allowed serial dongle on `1-1.3` is unplugged and a denied USB Mass Storage drive is plugged into `1-1.3`, the kernel claims the storage drive before user space runs unless EtherBus actively removes `del <busid>` from `match_busid` on unbind, unplug, error rollback, and startup reconciliation! `T001` tests this exact gadget swap live.
  3. **Silent network partition detection (`B5`)**: Writing `-1` to `usbip_sockfd` only starts async teardown (`kernel_sock_shutdown` + `usb_reset_device()`) once disconnect is known. On a silently blackholed link (unplugged cable / dropped VPN without `FIN`/`RST`), kernel `stub_rx` can sit blocked in `USED` indefinitely unless **bounded TCP keepalives** (`SO_KEEPALIVE`, `TCP_KEEPIDLE`, `TCP_KEEPINTVL`, `TCP_KEEPCNT`, e.g., `10s / 3s / 3` -> ~19 s detection) are configured on the accepted socket BEFORE handing its fd to `usbip_sockfd`. Post-disconnect kernel reset is tracked separately by monotonic `ReclaimTimeoutSeconds` (default 15 s) polling real `usbip_status` (`1=Available`, `2=Used`, `3=Error`).
  4. **Socket fd ownership & `.NET` `Socket.Dispose()` (`T001`)**: `usbip_sockfd_store` calls `sockfd_lookup(fd)` inside the writing process. `T001` empirically proves `.NET` fd release without `shutdown()`, handoff failure rollback, `-1` racing an already-completed disconnect, and daemon-restart orphan recovery before building higher layers.

## 2. Exact `v2` Control & Discovery Wire Compatibility (`RemoteControlClient.cs` & `UsbIpBackend.cs`)

- **Decision**:
  - Match `RemoteControlClient.cs:155-185` verbatim on pinned-TLS `TCP 3246` (UTF-8 `\n`-terminated lines <= 8192 B; `AUTH <32-hex-token> <CMD>`; JSON responses with `"status": "OK"` / `"status": "UNAUTHORIZED"`).
  - Use the exact existing **`LIST`** command returning `{"status":"OK","devices":[{"busid":"1-1.3","vid":"10c4","pid":"ea60","description":"..."}]}` (lowercase `busid` matching `UsbIpBackend.cs:227` `ParseControlApiDevices`!).
  - Update `UsbIpBackend.QueryHostAsync` (`windows/src/EtherBus.Service/UsbIpBackend.cs:54`) to query paired hosts via authenticated `TCP 3246` `LIST` FIRST, falling back cleanly to `TCP 3241` `LIST` for existing Android `v2` hosts (avoiding the empty-list `TCP 3240` fallback trap!).
  - Enforce Android-equivalent **5-attempt lockout** + concurrency-safe single-use check on 6-digit `PAIR` codes, printing the 64-hex server certificate fingerprint in CLI output for out-of-band verification.

## 3. Honest Data-Plane Security Boundary & IPv4-First Scope

- **Decision**:
  - Raw USB/IP `TCP 3240` (`OP_REQ_DEVLIST`/`OP_REQ_IMPORT`) carries no bearer token on the wire; binding to an explicit non-wildcard IPv4 address (`BindAddresses`, rejecting `0.0.0.0`) inside a trusted LAN or WireGuard/Tailscale overlay plus host firewall rules is the real data-plane access boundary.
  - Because `TCP 3240` is unauthenticated, `KernelExportState` records `ActiveRemoteIp` (raw TCP peer IP) rather than claiming a paired client identity, and CLI/docs explicitly note that revoking a `TCP 3246` pairing token revokes control-plane access only.
  - Fixed `TCP 3246` control port (matching `RemoteControlClient.TlsPort = 3246`) and IPv4/hostname peer scope for Spec `002` (IPv6 deferred until `DeviceLifecycleEngine.ParseAttachedPorts` adds IPv6 parsing).

## 4. `IpcPeerIdentity` Plumbing, CLI Consolidation & Empirical `systemd` Testing

- **Decision**:
  - Extend `IpcTransportListener.cs:177` and `NamedPipeIpcServer.cs:56` to pass an immutable kernel-derived `IpcPeerIdentity` (`SO_PEERCRED` `Uid`/`Gid` on Linux; elevation on Windows) per request, failing closed if unavailable and enforcing `uid == 0` / admin on `CreateHubPairingCode`, `RevokeHubPeer`, and `ForceDetachHubDevice`.
  - Reuse and extend existing `ControlCommandLine.cs` inside `EtherBus.Service` exposed via a tiny `/usr/bin/etherbus-cli` wrapper script in the `.deb`, avoiding a redundant 5th `.csproj`.
  - Do NOT guess `systemd` `ReadWritePaths` (`ProtectSystem=strict` does not restrict `/sys`, and generic USB driver unbind paths differ from `usbip-host` paths). Instead, test bind, unbind, rebind, hotplug, late `usbip-host` load, and installed `client`-only `.deb` upgrade **inside a real `systemd`-capable VM/container** (`T001` & `T020`) and adjust `etherbus.service` strictly based on empirical findings.
