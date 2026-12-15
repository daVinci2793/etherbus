# Implementation Plan: Symmetric Node & Linux USB/IP Host

**Branch**: `002-symmetric-node-headless-hub` | **Date**: 2026-12-14 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/002-symmetric-node-headless-hub/spec.md`

## Summary

Add a lean, reliable **Linux USB/IP Host (`role: host` / `both`)** capability to `EtherBus.Service` (`linux-x64` and `linux-arm64`) while preserving 100% compatibility with existing `v2` Windows, Linux, and Android clients. Begin with an expanded Linux VM `dummy_hcd` kernel proof (`T001`) validating `.NET` `usbip_sockfd` fd ownership/disposal, stale `match_busid` device-swap safety (allowed gadget replaced by denied storage gadget at the same bus ID), bounded TCP keepalive detection on blackholed links, `-1` disconnect races, and installed-unit `systemd` bind/unbind BEFORE building higher layers. Keep all pure policy/config/state logic in `EtherBus.Core`, load read-only `/etc/etherbus/hub.json` (clean `Client` default when absent), serve exact `v2` pinned-TLS `TCP 3246` `LIST` + 5-attempt-locked `PAIR` (updating `UsbIpBackend.QueryHostAsync` while keeping Android `TCP 3241` fallback), propagate immutable `IpcPeerIdentity` (`SO_PEERCRED`) into IPC dispatch for `uid == 0` host admin commands, expose `etherbus-cli` by extending `ControlCommandLine.cs` (no extra `.csproj`), and verify installed `client`-only `.deb` upgrades under running `systemd`.

## Technical Context

**Language/Version**: C# / `.NET 10 LTS` (`net10.0`, `TreatWarningsAsErrors=true` in `EtherBus.Core`, `EtherBus.Service`), Bash for Linux VM HIL, installed-upgrade test, and `.deb` packaging

**Primary Dependencies**: Standard `.NET 10` BCL (`System.Net.Security.SslStream`, `System.Net.Sockets`, `System.Text.Json`, `Microsoft.Extensions.Hosting.Systemd`), mainline Linux kernel modules (`usbip-host`, `vhci-hcd`, plus `dummy_hcd` + `libcomposite` for VM HIL)

**Storage**: Administrator-edited read-only `/etc/etherbus/hub.json` (absent = clean `Client` mode); service-managed TLS certificate, paired client tokens, and desktop `StaticPeers` strictly under `$STATE_DIRECTORY` (`/var/lib/etherbus/`, mode `0700`, files `0600`) / `%ProgramData%\EtherBus\` on Windows

**Testing**: xUnit unit/integration tests (`windows/tests/EtherBus.Tests`), Linux Docker suite (`.\dev.ps1 linux-docker-test`), installed `systemd` client-only `.deb` upgrade test, and Linux VM virtual-USB loopback HIL (`scripts/hil-linux-loopback.sh` with `dummy_hcd`, `configfs`, CDC-ACM echo responder, gadget-swap check, and packet-blackhole test)

**Target Platform**: Linux (`linux-x64`, `linux-arm64`: Debian 12/13, Ubuntu 24.04+, Raspberry Pi OS 64-bit, >= 2 GB RAM) as Symmetric Node / Host; Windows 11 (`win-x64`) and Linux as Client; unchanged Android TV compatibility

**Project Type**: Existing cross-platform `.NET 10` daemon (`EtherBus.Service` + `/usr/bin/etherbus-cli` wrapper), shared pure domain library (`EtherBus.Core`), and desktop UI (`EtherBus.UI`)

**Performance Goals**: No user-space URB relay (kernel `usbip-host` handles URB traffic after `OP_REQ_IMPORT` fd handoff); bounded silent-partition detection via configured TCP keepalives plus monotonic `ReclaimTimeoutSeconds` kernel-reset tracking

**Constraints**: Zero out-of-tree Linux kernel drivers; mainline `usbip-host` `MAX_BUSID = 16` cap enforced; non-wildcard IPv4 `BindAddresses` (IPv6 deferred); zero breaking changes to existing `v2` Android/Windows clients; strict `IpcPeerIdentity.IsAdmin` split; zero client-only `systemd` upgrade regressions

**Scale/Scope**: 1..16 concurrently bound physical USB devices per Linux host over trusted LAN or WireGuard/Tailscale

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- **Article I (Functional Core, Imperative Shell)**: **PASS**. Anti-recursion, stable `ControllerPath` + `PortChain` matching, allowlist evaluation, config validation, pairing lockout state, and monotonic `KernelExportState` live as pure `Result<T>` modules in `EtherBus.Core`.
- **Article II (Cross-Platform Least-Privilege Service Architecture, `.NET 10 LTS`)**: **PASS**. Single `EtherBus.Service` binary handles `client`, `host`, `both`, and extended `ControlCommandLine` (`etherbus-cli`); `/etc/etherbus/hub.json` stays read-only to the service while state/keys remain in `$STATE_DIRECTORY`; immutable `IpcPeerIdentity` (`SO_PEERCRED`) gates all host admin IPC commands to `uid == 0`.
- **Article III (Safe Defaults & Fail-Closed Device Policies)**: **PASS**. Explicit default-deny allowlist + active `match_busid` cleanup prevents stale kernel claims on device swap; Mass Storage (`0x08`) requires explicit `allowMassStorage: true`; ambiguous controller paths or malformed configs fail closed.
- **Article IV (Human-Centered UX/UI)**: **PASS**. Zero extra friction on existing `v2` Windows/Android gaming UX; clear table and `--json` CLI output; static peers integrate cleanly into existing host management.
- **Article V (Deterministic DevX & Verification)**: **PASS**. Expanded Linux VM kernel proof (`T001`) executes first; installed `systemd` client-only `.deb` upgrade test built and executed (`T020`); virtual-USB checks explicitly separated from two-machine Windows and physical Raspberry Pi `arm64` hardware sign-off.
- **Deployment Compatibility**: **PASS**. Absent `/etc/etherbus/hub.json` defaults cleanly to `NodeRole.Client`; existing `/var/lib/etherbus/{state.json,gamepad.key}` preserved byte-for-byte across upgrades.

*Post-Design Re-Check*: **PASS** (zero constitution violations).

## Project Structure

### Documentation (this feature)

```text
specs/002-symmetric-node-headless-hub/
├── spec.md                              # Hardened lean specification
├── plan.md                              # This implementation plan
├── research.md                          # Primary Linux 6.12 kernel & v2 compatibility research
├── data-model.md                        # Constrained entities, keepalives, lockout, and kernel state machine
├── contracts/
│   └── hub-config-and-protocol.md       # Read-only hub.json, v2 TCP 3246 LIST/PAIR, TCP 3240, IPC/CLI contracts
├── quickstart.md                        # Expanded spike, unit, VM HIL, installed-upgrade, and hardware sign-off guide
└── checklists/
    └── requirements.md                  # 16/16 specification quality checklist
```

### Source Code (repository root)

```text
windows/src/
├── EtherBus.Core/
│   ├── HubDomainModels.cs               # NodeRole, KernelDeviceStatus, IpcPeerIdentity, PhysicalUsbDevice
│   ├── HubConfigModels.cs               # HubConfiguration, StaticPeerEntry, AllowlistRule
│   ├── HubConfigValidator.cs            # Pure fail-closed validator (non-wildcard IPv4, MAX_BUSID <= 16, keepalives)
│   ├── HubPolicyEngine.cs               # Pure anti-recursion + stable controller/port & VID:PID matcher
│   ├── HubKernelStateEngine.cs          # Pure monotonic Available/Attaching/Active/Reclaiming/Error state machine
│   ├── HubPairingModels.cs              # HubPairingCode with monotonic expiry + 5-attempt lockout
│   └── IpcProtocol.cs                   # Extended local IPC commands with admin-required classification
├── EtherBus.Service/
│   ├── Hub/
│   │   ├── HubConfigurationLoader.cs    # Reads /etc/etherbus/hub.json (absent = Client; invalid = fail-closed)
│   │   ├── HubIdentityStore.cs          # Hub TLS cert + paired 32-hex tokens in $STATE_DIRECTORY
│   │   ├── IUsbHostExporter.cs          # Linux host exporter interface
│   │   ├── LinuxSysfsUsbEnumerator.cs   # Parses /sys/bus/usb/devices, realpath vhci_hcd, ControllerPath+PortChain
│   │   ├── LinuxUsbIpHostExporter.cs    # Manages match_busid add/del, usbip_status, bind rollback, usbip_sockfd & -1
│   │   ├── LinuxUsbIpHostListener.cs    # Non-wildcard TCP 3240 v0x0111 handshake + TCP keepalives + fd handoff
│   │   ├── HubControlPlaneServer.cs     # Exact v2 pinned-TLS TCP 3246 server (PAIR w/ lockout, VERIFY, UNPAIR, LIST)
│   │   └── HubHostWorker.cs             # Coordinates config load, startup match_busid/orphan cleanup, reclaim monitor
│   ├── IpcTransportListener.cs          # Extracts immutable SO_PEERCRED IpcPeerIdentity per accepted connection
│   ├── NamedPipeIpcServer.cs            # Enforces IpcPeerIdentity.IsAdmin per command; rejects missing credentials
│   ├── ControlCommandLine.cs            # Extended CLI (status, devices, pair, peers, detach, config validate --json)
│   ├── ServiceStateStore.cs             # Persists client StaticPeers alongside KnownHosts on Windows & Linux
│   ├── UsbIpBackend.cs                  # Queries paired hosts via TCP 3246 LIST first; preserves Android TCP 3241 fallback
│   ├── ReconcilerWorker.cs              # Reconciles saved StaticPeers alongside LAN discovery
│   └── Program.cs                       # Starts Client, Host, or Both workers based on NodeRole
└── tests/EtherBus.Tests/
    ├── HubPolicyEngineTests.cs          # Anti-recursion, controller+port ambiguity, Mass Storage opt-in
    ├── HubKernelStateEngineTests.cs     # Monotonic reclaim timeout, Error quarantine, startup orphan & match_busid rules
    ├── HubConfigValidatorTests.cs       # Non-wildcard IPv4, keepalives, MAX_BUSID <= 16, StaticPeers, absent=Client
    └── HubEndToEndClientAndIpcTests.cs  # UsbIpBackend TCP 3246 LIST + Android 3241 fallback, 5-attempt lockout, concurrent IPC auth

packaging/debian/
├── etherbus.service                     # Adjusted ONLY per empirical installed-unit T001/T020 verification
└── build-deb.sh                         # Packages /usr/bin/etherbus-cli wrapper + /etc/etherbus/hub.json.example

scripts/
├── hil-linux-loopback.sh                # Linux VM dummy_hcd + configfs spike & HIL (gadget swap, blackhole keepalive, systemd)
└── test-deb-client-upgrade.sh           # Installed client-only .deb upgrade test under running systemd
```

**Structure Decision**: Keeps the existing 4-project solution (`EtherBus.Core`, `EtherBus.Service`, `EtherBus.UI`, `EtherBus.Tests`) with zero new `.csproj` bloat by extending `ControlCommandLine.cs` and packaging a thin `/usr/bin/etherbus-cli` wrapper, preserving full `v2` compatibility.

## Complexity Tracking

No constitution violations; zero entries required.
