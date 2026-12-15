# Feature Specification: Symmetric Node & Linux USB/IP Host

**Feature Branch**: `002-symmetric-node-headless-hub`

**Created**: 2026-12-14

**Status**: Draft (Reviewed & Hardened)

**Input**: User description: "Evolve EtherBus on Linux (`x64` and `arm64`) into a Symmetric Node supporting `client`, `host`, or `both` roles so any Linux machine or SBC (such as a Raspberry Pi) can serve local physical USB peripherals over mainline kernel `usbip-host` with default-deny allowlisting, anti-recursion safety, kernel-truth disconnect recovery, WireGuard/routed static peer support, root-gated CLI administration, and virtual-USB kernel verification before hardware."

## Clarifications

### Session 2026-12-14

- **Lean Scope Decision**: Keep Spec `002` focused on a cohesive Linux USB/IP Host milestone that reuses the exact `v2` Windows/Linux/Android pairing and `LIST` wire contracts, avoiding protocol bifurcation and keeping living-room UX frictionless.
- **Honest Data-Plane Boundary**: Raw USB/IP `TCP 3240` (`OP_REQ_DEVLIST`/`OP_REQ_IMPORT`) is unauthenticated on the wire; the trusted LAN or overlay VPN (WireGuard / Tailscale) plus host firewall rules serve as the data-plane access control and encryption boundary. Revoking a `TCP 3246` pairing token revokes control-plane access only and does not authenticate raw `TCP 3240`. Wildcard `0.0.0.0` binds are rejected.
- **Read-Only Administrator Config**: `/etc/etherbus/hub.json` is strictly administrator-edited (read-only to the service); `etherbus-cli` validates config without mutating `/etc/etherbus/hub.json`, and an absent `/etc/etherbus/hub.json` cleanly means legacy `NodeRole.Client`.
- **IPv4-First Scope**: IPv6 peer addressing and `usbip port` IPv6 parsing are deferred to a follow-up update (`DeviceLifecycleEngine.ParseAttachedPorts` currently targets IPv4/hostnames).
- **Deferred Follow-Up Specs**: Linux `evdev` + `FF_RUMBLE` living-room gamepad hosting (`Spec 004`), built-in TLS USB/IP data tunneling (`Spec 005`), and Windows-as-Host (`Spec 006`).

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Linux Node Hosting Local USB Devices Over LAN or WireGuard (Priority: P1)

A user installs EtherBus on a Linux PC, home server, or Raspberry Pi (`x64` or `arm64`), configures `/etc/etherbus/hub.json` with `role: host` (or `both`), an explicit non-wildcard LAN/WireGuard IPv4 bind address, and allowlist rules for desired physical USB devices, and attaches them from a Windows or Linux EtherBus client using mainline kernel `usbip-host` with zero out-of-tree host drivers.

**Why this priority**: Giving Linux nodes a clean, reliable, driver-free host role is the core capability that turns any Linux machine or Raspberry Pi into a symmetric USB-over-IP hub.

**Independent Test**: Run `EtherBus.Service` in `both` mode under installed `systemd` on a Linux VM with a kernel `dummy_hcd` + `configfs` virtual CDC-ACM serial gadget (with an active gadget-side echo responder on `/dev/ttyGS0`), allow it in `/etc/etherbus/hub.json`, attach from a client, exchange bidirectional serial bytes cleanly, detach, and confirm imported virtual USB devices are never re-exported.

**Acceptance Scenarios**:

1. **Given** a Linux node running with `host` or `both` role enabled and an explicitly allowed physical USB peripheral connected, **When** a Windows or Linux client queries and attaches the device, **Then** the device binds through mainline `usbip-host` and functions natively on the client machine.
2. **Given** a symmetric node (`both` role) that has imported a remote USB device via client virtual USB infrastructure, **When** the node enumerates local USB devices for hosting, **Then** every imported virtual USB device and every USB hub is unconditionally excluded so export-recursion loops cannot occur.
3. **Given** an existing `client`-only Linux installation with no `/etc/etherbus/hub.json` and without `usbip-host` loaded, **When** the `.deb` package upgrades and restarts `etherbus.service` under running `systemd`, **Then** the service starts cleanly in `client` mode with zero regressions and preserves `/var/lib/etherbus/` state and pairing keys byte-for-byte.

---

### User Story 2 - Stable Device Targeting, Stale-Match Prevention & Kernel-Truth Recovery (Priority: P1)

An operator connects multiple physical USB peripherals (including identical serial adapters without unique serial numbers, alongside local keyboards or USB boot storage) to a headless Linux host. Newly plugged devices stay unshared by default until matched by an explicit allowlist rule, stale kernel `match_busid` entries are cleared so a denied storage device plugged into a previously allowed port is never grabbed by `usbip-host`, and silent network partitions or daemon crashes recover cleanly against real kernel `usbip_status`.

**Why this priority**: Safe defaults prevent accidental hijacking of boot disks or keyboards (even across unplug/swap), stable port matching handles identical serial adapters cleanly, and bounded TCP keepalives plus kernel-state reconciliation prevent wedged USB ports on headless hosts.

**Independent Test**: On a Linux VM with `dummy_hcd`, bind an allowed virtual serial gadget, unplug it and plug a denied virtual `mass_storage` gadget into the exact same bus ID (verifying `usbip-host` does not claim it), blackhole packets mid-session (verifying TCP keepalives detect the silent partition and kernel teardown returns `usbip_status` to `Available`), and restart the daemon mid-connection to confirm orphan cleanup.

**Acceptance Scenarios**:

1. **Given** an allowed USB device unplugged from a port and replaced at the same bus ID by a denied USB Mass Storage device (including across daemon restart), **When** the replacement enumerates, **Then** stale `match_busid` cleanup ensures `usbip-host` never claims the unallowed storage device, leaving local Linux drivers undisturbed.
2. **Given** two identical USB devices lacking unique serial numbers plugged into distinct physical ports, **When** an administrator pins rules by stable USB controller `sysfs` ancestry and downstream port chain, **Then** each port maps deterministically across unplug/replug cycles and reboots, failing closed if controller topology is ambiguous.
3. **Given** an actively attached client whose network path is silently blackholed or a host daemon crash/restart mid-session, **When** TCP keepalives expire or the daemon restarts, **Then** the host tracks real kernel `usbip_status` (`Reclaiming` until kernel reports `Available`, or `Error` quarantine if kernel reset fails) and never grants a new attach before kernel cleanup completes.

---

### User Story 3 - Compatible Pairing, Routed Static Peers & Root-Gated CLI Administration (Priority: P2)

An operator administers a headless Linux host over SSH using `etherbus-cli` (creating a rate-limited 6-digit pairing code while displaying the hub's TLS certificate fingerprint, viewing devices and raw active client IPs, revoking paired control-plane peers, detaching a stuck kernel session, or validating `/etc/etherbus/hub.json` with `--json` output) and connects from Windows or Linux clients across routed VLANs or WireGuard using saved static peer addresses alongside existing LAN discovery.

**Why this priority**: Headless SBCs and servers have no local display; reusing the exact `v2` pinned-TLS `TCP 3246` pairing and `LIST` JSON contracts gives existing Windows and Linux clients zero-friction interoperability while keeping administrative host actions strictly gated to root.

**Independent Test**: Run `sudo etherbus-cli pair` on a headless Linux host, pair from a Windows/Linux client saved as a static peer across a non-broadcast link, verify `UsbIpBackend` queries authenticated `LIST` over `TCP 3246` (while Android `TCP 3241` fallback stays intact), confirm 5 failed pairing attempts lock out the code, and confirm non-root `etherbus`-group IPC callers are denied root-only admin commands while succeeding on read-only status/devices.

**Acceptance Scenarios**:

1. **Given** a headless Linux host with no display, **When** a root administrator runs `sudo etherbus-cli pair`, **Then** the CLI prints the hub's 64-hex TLS certificate fingerprint alongside a single-use 6-digit code protected by a 5-attempt lockout, allowing Windows/Linux clients to pair over `TCP 3246` using the existing `v2` pairing flow.
2. **Given** a paired client connected to a Linux host (including via a saved static peer IP/hostname over WireGuard), **When** `UsbIpBackend` queries the host for devices, **Then** it uses authenticated `LIST` over pinned-TLS `TCP 3246` (preserving `TCP 3241` fallback for legacy Android hosts) and feeds normal UI discovery, attach, and favorite reconnect seamlessly.
3. **Given** a non-root user in the `etherbus` local IPC group, **When** that user invokes read-only commands (`status`, `devices`, `config validate`) vs administrative host commands (`pair`, `peers revoke`, `detach`), **Then** read-only commands succeed while administrative commands fail closed because kernel-derived peer credentials are not `uid == 0`.

---

### Edge Cases

- What happens if an administrator configures more than `16` allowed bound devices? Mainline Linux `usbip-host` (`MAX_BUSID = 16` in Linux 6.1–6.12) caps simultaneous bindings at `16`; the host MUST enforce and clearly report that cap (accounting for any externally bound `match_busid` entries owned by other software).
- What happens if another tool on the same Linux host already bound a USB device via `usbip-host`? EtherBus MUST track its own bound bus IDs cleanly and avoid silently clobbering or assuming ownership of externally bound devices without clear diagnostics.
- What happens when `EtherBus.Service` crashes or restarts while Linux still holds an active `usbip_sockfd` TCP connection? Startup reconciliation MUST inspect live kernel `usbip_status` and tear down orphaned EtherBus-owned sessions cleanly before allowing new attaches.
- What happens if a silent network blackhole drops all packets without sending TCP `FIN`/`RST`? Bounded TCP keepalives configured on the accepted socket before `usbip_sockfd` handoff MUST cause kernel `stub_rx` to detect the dead peer within the configured keepalive window, after which `ReclaimTimeoutSeconds` bounds kernel reset into `Available` or `Error`.
- What happens if `/etc/etherbus/hub.json` does not exist? Missing `/etc/etherbus/hub.json` MUST cleanly activate default `NodeRole.Client` mode with zero errors (preserving seamless upgrades for client-only machines); only a present-but-malformed `/etc/etherbus/hub.json` fails closed.
- What happens if the system clock jumps on a Raspberry Pi without an RTC battery? Pairing expiry, keepalive deadlines, and kernel reclaim timeouts MUST use monotonic elapsed time rather than wall-clock timestamps.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Every `EtherBus.Service` node MUST support a configurable `NodeRole` (`client`, `host`, or `both`), cleanly defaulting to `client` whenever `/etc/etherbus/hub.json` is absent so existing installations upgrade without change.
- **FR-002**: On Linux (`x64` and `arm64`), a node with `host` or `both` role enabled MUST enumerate, bind, export, and unbind local physical USB devices through mainline Linux kernel `usbip-host` without out-of-tree kernel drivers, enforcing and reporting the mainline kernel cap (`<= 16` bound bus IDs) and respecting externally owned `match_busid` entries.
- **FR-003**: The Linux host exporter MUST enforce an unconditional anti-recursion invariant: any USB device whose canonical `sysfs` path includes `vhci_hcd`, as well as all root hubs and USB hubs (`0x09`), MUST be excluded from enumeration and export.
- **FR-004**: The Linux host MUST default to an explicit allowlist (default-deny) and MUST actively remove EtherBus `match_busid` registrations on unbind, unplug, failure, and startup reconciliation so a denied device (such as Mass Storage `0x08`) plugged into a previously allowed bus ID is never claimed by `usbip-host`.
- **FR-005**: Allowlist rules MUST support deterministic matching by either hardware identity (`VID:PID` with optional `SerialNumber`) or stable physical USB controller `sysfs` ancestry plus downstream port chain, failing closed if controller topology is ambiguous across reboots, and requiring explicit `allowMassStorage: true` for any device/interface with class `0x08`.
- **FR-006**: The Linux host MUST separate silent-partition detection from kernel-reset recovery: accepted `TCP 3240` sockets MUST configure bounded TCP keepalives before `usbip_sockfd` handoff, and the host MUST track real kernel `usbip_status` (`Available`, `Attaching`, `Active`, `Reclaiming`, `Error`) using monotonic time, reconciling orphaned sessions on startup and never accepting a new attach until kernel cleanup reports `Available`.
- **FR-007**: The Linux host MUST require explicit non-wildcard IPv4 `BindAddresses` (rejecting `0.0.0.0`) and clearly document in spec, docs, and CLI that trusted LAN or WireGuard/Tailscale network + firewall rules are the `TCP 3240` data-plane security boundary, reporting raw remote peer IP (`ActiveRemoteIp`) rather than claiming paired control-plane identity on `TCP 3240`.
- **FR-008**: The Linux host MUST serve authenticated node control on pinned-TLS `TCP 3246` using the exact existing `v2` JSON wire format (`{"status":"OK", ...}` / `{"status":"UNAUTHORIZED"}`, 32-hex bearer tokens, and `LIST` with lowercase `busid`), and `UsbIpBackend.QueryHostAsync` MUST query paired hosts over authenticated `TCP 3246` `LIST` while preserving legacy `TCP 3241` fallback for Android hosts.
- **FR-009**: Headless pairing codes on `TCP 3246` MUST be single-use, short-lived (monotonic expiry), concurrency-safe, rate-limited with a 5-attempt lockout (matching Android), and display the hub's 64-hex TLS certificate fingerprint in CLI output for out-of-band verification.
- **FR-010**: Clients (Windows and Linux) MUST support persisted IPv4/hostname `StaticPeers` (always connecting on `TCP 3246` / `3240`, persisted in `ServiceStateStore` on desktop clients and optionally seeded in `/etc/etherbus/hub.json` on headless Linux) alongside existing LAN discovery so routed VLAN and WireGuard hosts work without broadcast discovery.
- **FR-011**: Administrator-authored host configuration MUST live read-only to the service at `/etc/etherbus/hub.json` (fail-closed if present and invalid; clean `Client` default if absent), while service-managed TLS identity, paired client tokens, and client state MUST remain in `$STATE_DIRECTORY` (`/var/lib/etherbus/`, mode `0700`, files `0600`) per FHS 3.0.
- **FR-012**: Local IPC (`IpcTransportListener` -> `NamedPipeIpcServer`) MUST propagate immutable kernel-derived peer credentials (`SO_PEERCRED` `Uid`/`Gid` on Linux; elevation on Windows) through request dispatch, failing closed if unavailable, and enforcing `uid == 0` / admin privilege on host administrative commands (`CreateHubPairingCode`, `RevokeHubPeer`, `ForceDetachHubDevice`) while keeping read-only and client commands accessible to the `etherbus` group.
- **FR-013**: Headless CLI administration (`etherbus-cli`, extending existing `ControlCommandLine` via `/usr/bin/etherbus-cli`) MUST expose `status`, `devices`, `pair`, `peers list|revoke`, `detach`, and `config validate` with human-readable and `--json` output (without mutating `/etc/etherbus/hub.json`).
- **FR-014**: Linux `systemd` packaging MUST be verified by an actual installed `client`-only `.deb` upgrade test under running `systemd` (absent `hub.json`, unloaded `usbip-host`, byte-for-byte state/key preservation) plus real installed-unit bind/unbind/rebind tests rather than assumed `ReadWritePaths` rules.
- **FR-015**: Structured operational logs MUST record device bind/unbind, `match_busid` cleanup, raw peer attach/detach/reclaim outcomes, kernel error quarantine, and pairing/lockout failures without logging secrets or bearer tokens.
- **FR-016**: Implementation MUST start with an expanded Linux VM `dummy_hcd` + `configfs` kernel spike proving `.NET` `usbip_sockfd` fd ownership/disposal, `match_busid` device-swap safety (allowed gadget replaced by denied storage gadget at the same bus ID), failed-bind rollback, `-1` disconnect races, TCP keepalive blackhole detection, and installed-unit bind/unbind before building higher layers.

### Key Entities *(include if feature involves data)*

- **HubConfiguration**: Administrator-authored read-only configuration (`/etc/etherbus/hub.json`) specifying `NodeRole`, non-wildcard IPv4 `BindAddresses`, TCP keepalive tuning, monotonic `ReclaimTimeoutSeconds`, `MaxBoundDevices` (`<= 16`), `StaticPeers`, and `AllowlistRules`.
- **PhysicalUsbDevice**: Locally enumerated USB peripheral with transient `BusId`, stable `ControllerPath`, `PortChain`, `VendorId`, `ProductId`, optional `SerialNumber`, USB device/interface classes, and derived anti-recursion exclusion flag.
- **AllowlistRule**: Explicit rule targeting a device by `ControllerPath` + `PortChain` or `HardwareId` (`VID:PID` + optional `SerialNumber`), with `AllowMassStorage` opt-in and friendly `Label`.
- **KernelExportState**: Reconciled per-device host state (`Available`, `Attaching`, `Active`, `Reclaiming`, `Error`) combining kernel `usbip_status`, raw `ActiveRemoteIp` (when attached), monotonic timestamps, and diagnostic error text.
- **StaticPeerEntry**: Saved remote host endpoint (`Name`, IPv4/hostname `Host`, fixed `TCP 3246` / `3240`) persisted for routed/WireGuard networks.
- **IpcPeerIdentity**: Immutable kernel-derived caller identity (`IsAdmin`, `Uid`, `Gid`) passed from `IpcTransportListener` into `NamedPipeIpcServer` per request.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: On a fresh Debian or Raspberry Pi (`x64` or `arm64`) node, an operator can install the `.deb`, configure `/etc/etherbus/hub.json`, pair via `sudo etherbus-cli pair` over pinned-TLS `TCP 3246`, and attach/use an allowed USB device from a Windows or Linux client in under 5 minutes without out-of-tree host drivers.
- **SC-002**: 100% of imported virtual USB devices (`/vhci_hcd.`), USB hubs (`0x09`), and denied devices (including a denied Mass Storage gadget plugged into a bus ID previously held by an allowed gadget) remain unclaimed by `usbip-host` under Linux VM `dummy_hcd` testing.
- **SC-003**: Silent packet blackholing triggers TCP keepalive detection and kernel teardown back to `Available` (or explicit `Error` quarantine on failed kernel reset) cleanly without rebooting, and daemon restart reconciles orphaned kernel sessions cleanly.
- **SC-004**: An actual installed `client`-only `.deb` upgrade under running `systemd` (with no `/etc/etherbus/hub.json` and `usbip-host` unloaded) restarts cleanly with 100% byte-for-byte preservation of `/var/lib/etherbus/` state and keys.
- **SC-005**: 100% of non-root `etherbus`-group IPC callers are rejected on root-only host admin commands under concurrent dispatch tests, and 6-digit pairing codes enforce a 5-attempt lockout.
- **SC-006**: Full `UsbIpBackend` / `ReconcilerWorker` client flows (discovery, attach, favorite reconnect, re-pairing) pass against both Linux hosts (`TCP 3246` `LIST`) and existing Android `v2` hosts (`TCP 3241` fallback) with 0 regressions.

## Assumptions

- **Target Hardware & OS**: Linux host nodes run Debian 12/13, Ubuntu 24.04+, or Raspberry Pi OS 64-bit (`x64` or `arm64`, >= 2 GB RAM) with mainline kernels supplying `usbip-host` and `vhci-hcd`.
- **Network Security Boundary**: Trusted LAN or WireGuard/Tailscale overlay + host firewall rules protect raw `TCP 3240` USB/IP traffic; IPv4/hostnames are supported in Spec `002` (IPv6 deferred until `DeviceLifecycleEngine` parses IPv6 `usbip port` output).
- **Explicit Non-Goals (Deferred)**: Linux `evdev` + `FF_RUMBLE` gamepad hosting (`Spec 004`), built-in TLS data-plane tunneling (`Spec 005`), Windows-as-Host (`Spec 006`), hardware OTG gadget / BIOS HDMI IP-KVM, and WAN Isochronous A/V transcoding.
