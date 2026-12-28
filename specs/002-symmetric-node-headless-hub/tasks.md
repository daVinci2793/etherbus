---
description: "Hardened, spike-first, dependency-ordered task list for 002-symmetric-node-headless-hub"
---

# Tasks: Symmetric Node & Linux USB/IP Host

**Input**: Design documents from `specs/002-symmetric-node-headless-hub/`

**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/hub-config-and-protocol.md`, `quickstart.md`

## Format: `[ID] [P?] [Story?] Description`

- **[P]**: Can run in parallel (different files, no dependencies on incomplete tasks)
- **[Story]**: User story label (`[US1]`, `[US2]`, `[US3]`) required for user story phases only

---

## Phase 1: Expanded Kernel & `systemd` Spike (Run FIRST)

**Purpose**: Empirically prove the highest-risk Linux kernel and `systemd` mechanics on a real Linux VM before building higher layers

- [X] T001 Build and execute the expanded Linux VM kernel proof (`scripts/hil-linux-loopback.sh` Phase 1 harness using `dummy_hcd`, `configfs` CDC-ACM with `/dev/ttyGS0` echo responder, and `mass_storage`) inside an installed `etherbus.service` unit proving: (a) `.NET` `usbip_sockfd` fd ownership and safe post-handoff release without `shutdown()`, (b) `match_busid` cleanup when an allowed CDC-ACM gadget is swapped for a denied `mass_storage` gadget at the same bus ID (including across daemon restart), (c) failed-bind rollback, (d) bounded TCP keepalive detection on packet blackholing and `-1` racing an already-completed disconnect, and (e) exact `systemd` unit permissions actually required for bind/unbind/rebind

**Checkpoint**: Real Linux kernel fd ownership, `match_busid` device-swap safety, keepalive partition detection, and installed-unit `systemd` behavior are empirically proven.

---

## Phase 2: Foundational (Pure Functional Core & Unit Tests: `EtherBus.Core`)

**Purpose**: Pure, side-effect-free domain models, config validator, policy engine, pairing lockout, and monotonic kernel-state machine that all user stories rely on

- [X] T002 [P] Create core hub enums, caller identity, and physical-device records in `windows/src/EtherBus.Core/HubDomainModels.cs` implementing `data-model.md` `NodeRole`, `KernelDeviceStatus`, `IpcPeerIdentity.IsAdmin`, `IpcPeerIdentity.Uid`, `IpcPeerIdentity.Gid`, `PhysicalUsbDevice.BusId`, `PhysicalUsbDevice.CanonicalSysfsPath`, `PhysicalUsbDevice.ControllerPath`, `PhysicalUsbDevice.PortChain`, `PhysicalUsbDevice.VendorId`, `PhysicalUsbDevice.ProductId`, `PhysicalUsbDevice.SerialNumber`, `PhysicalUsbDevice.DeviceClass`, `PhysicalUsbDevice.InterfaceClasses`, and derived `PhysicalUsbDevice.IsExcludedByInvariant`
- [X] T003 [P] Create configuration records and fail-closed validator in `windows/src/EtherBus.Core/HubConfigModels.cs` and `windows/src/EtherBus.Core/HubConfigValidator.cs` enforcing `data-model.md` `HubConfiguration.SchemaVersion`, `HubConfiguration.Role`, `HubConfiguration.BindAddresses` (non-wildcard IPv4 only), `HubConfiguration.TcpKeepAliveIdleSeconds`, `HubConfiguration.TcpKeepAliveIntervalSeconds`, `HubConfiguration.TcpKeepAliveRetryCount`, `HubConfiguration.ReclaimTimeoutSeconds`, `HubConfiguration.MaxBoundDevices` (<= 16), `HubConfiguration.StaticPeers` (`StaticPeerEntry.Name`, `StaticPeerEntry.Host`), and `HubConfiguration.AllowlistRules`
- [X] T004 [P] Create pure default-deny policy evaluator in `windows/src/EtherBus.Core/HubPolicyEngine.cs` enforcing unconditional `/vhci_hcd.` and USB hub (`0x09`) exclusion, `AllowMassStorage` opt-in, stable `ControllerPath` + `PortChain` matching with fail-closed ambiguity handling, and `HardwareId` matching per `data-model.md` `AllowlistRule.Id`, `AllowlistRule.ControllerPath`, `AllowlistRule.PortChain`, `AllowlistRule.HardwareId`, `AllowlistRule.SerialNumber`, `AllowlistRule.AllowMassStorage`, and `AllowlistRule.Label`
- [X] T005 [P] Create pure monotonic kernel-state reconciliation engine and 5-attempt-locked pairing models in `windows/src/EtherBus.Core/HubKernelStateEngine.cs` and `windows/src/EtherBus.Core/HubPairingModels.cs` implementing `data-model.md` `KernelExportState.BusId`, `KernelExportState.Status`, `KernelExportState.ActiveRemoteIp`, `KernelExportState.StateEnteredMonotonicMs`, `KernelExportState.LastError`, `HubPairingCode.CodeHash`, `HubPairingCode.ExpiresAtMonotonicMs`, and `HubPairingCode.FailedAttempts`
- [X] T006 Add deterministic xUnit suites covering anti-recursion, controller+port ambiguity, Mass Storage opt-in, non-wildcard IPv4 & `MAX_BUSID <= 16`, keepalive bounds, monotonic reclaim timeout, `Error` quarantine, startup orphan & `match_busid` cleanup, and 5-attempt pairing lockout in `windows/tests/EtherBus.Tests/HubPolicyEngineTests.cs`, `windows/tests/EtherBus.Tests/HubKernelStateEngineTests.cs`, and `windows/tests/EtherBus.Tests/HubConfigValidatorTests.cs`

**Checkpoint**: `.\dev.ps1 win-test` passes with all pure functional invariants verified.

---

## Phase 3: User Story 1 & 2 - Linux Host Configuration, Safe `usbip-host` Export & Kernel-Truth Recovery (Priority: P1) (MVP)

**Goal**: Load read-only `/etc/etherbus/hub.json` (absent = clean `Client` default), reconcile startup `match_busid` and orphaned kernel sessions before accepting attaches, export explicitly allowed physical USB devices over non-wildcard IPv4 `TCP 3240` with bounded TCP keepalives and safe `match_busid` cleanup, and recover cleanly from silent partitions or daemon crashes.

**Independent Test**: Run `EtherBus.Service` in `both` mode under installed `systemd` on a Linux VM with `dummy_hcd`; verify CDC-ACM serial echo, denied `mass_storage` gadget swap at the same bus ID, `/vhci_hcd.` exclusion, packet-blackhole keepalive recovery, and daemon-restart orphan cleanup.

- [X] T007 [P] [US1] Implement `HubConfigurationLoader` in `windows/src/EtherBus.Service/Hub/HubConfigurationLoader.cs` loading read-only `/etc/etherbus/hub.json` (returning default `NodeRole.Client` cleanly when absent; failing closed with clear diagnostics when present and invalid)
- [X] T008 [P] [US1] Define `IUsbHostExporter` in `windows/src/EtherBus.Service/Hub/IUsbHostExporter.cs` and implement `LinuxSysfsUsbEnumerator` in `windows/src/EtherBus.Service/Hub/LinuxSysfsUsbEnumerator.cs` parsing `/sys/bus/usb/devices`, canonical `realpath` `/vhci_hcd.` detection, and stable `ControllerPath` + `PortChain` extraction
- [X] T009 [US2] Implement `LinuxUsbIpHostExporter` in `windows/src/EtherBus.Service/Hub/LinuxUsbIpHostExporter.cs` tracking EtherBus-owned bus IDs vs externally owned `match_busid` entries, enforcing `MaxBoundDevices <= 16`, actively calling `match_busid` `del <busid>` on unbind/unplug/rollback/startup cleanup, reading real `usbip_status`, performing the proven `T001` `usbip_sockfd` handoff, and issuing `-1` teardown
- [X] T010 [US1] Implement `LinuxUsbIpHostListener` (`OP_REQ_DEVLIST`/`OP_REP_DEVLIST` and `OP_REQ_IMPORT`/`OP_REP_IMPORT` bound strictly to explicit non-wildcard IPv4 `BindAddresses`) in `windows/src/EtherBus.Service/Hub/LinuxUsbIpHostListener.cs` applying configured `TCP_KEEPIDLE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT` keepalives before fd handoff, recording raw `ActiveRemoteIp`, and rejecting attaches unless `Status == Available`
- [X] T011 [US2] Implement `HubHostWorker` in `windows/src/EtherBus.Service/Hub/HubHostWorker.cs` and wire `NodeRole` (`Client`, `Host`, `Both`) in `windows/src/EtherBus.Service/Program.cs` coordinating startup `match_busid` + orphan reconciliation BEFORE opening `TCP 3240`, serialized (`SemaphoreSlim`) device sync, monotonic `Reclaiming` monitor (`usbip_status` polling + `Error` quarantine), and structured secret-free operational logging

**Checkpoint**: Headless Linux nodes export explicitly allowed USB devices safely with active `match_busid` cleanup, keepalive partition detection, and startup orphan recovery.

---

## Phase 4: User Story 3 - Compatible `v2` Pairing, Static Peers & Root-Gated CLI Administration (Priority: P2)

**Goal**: Serve exact `v2` pinned-TLS `TCP 3246` JSON (`PAIR` with 5-attempt lockout, `VERIFY`, `UNPAIR`, `LIST` with lowercase `busid`), update `UsbIpBackend.QueryHostAsync` to query paired hosts over `TCP 3246` `LIST` while preserving Android `TCP 3241` fallback, persist `StaticPeers` across Windows & Linux clients, propagate immutable `IpcPeerIdentity` (`SO_PEERCRED`) through IPC dispatch, and expose `etherbus-cli` via extended `ControlCommandLine.cs`.

**Independent Test**: Run `sudo etherbus-cli pair` (verifying 64-hex fingerprint output and 5-attempt lockout), pair from a static-peer client, run full `UsbIpBackend`/`ReconcilerWorker` discovery + attach + favorite reconnect against both Linux host and Android `v2` fallback, and verify concurrent root vs non-root `etherbus`-group IPC authorization.

- [X] T012 [P] [US3] Implement `HubIdentityStore` in `windows/src/EtherBus.Service/Hub/HubIdentityStore.cs` storing the hub TLS certificate and paired 32-hex client tokens strictly under `$STATE_DIRECTORY` (`/var/lib/etherbus/`, mode `0600`)
- [X] T013 [US3] Implement `HubControlPlaneServer` on pinned-TLS `TCP 3246` in `windows/src/EtherBus.Service/Hub/HubControlPlaneServer.cs` matching `RemoteControlClient.cs` verbatim (`PAIR` with concurrency-safe 5-attempt lockout, `VERIFY`, `UNPAIR`, and `LIST` returning lowercase `busid`) per `contracts/hub-config-and-protocol.md`
- [X] T014 [US3] Update `ServiceStateStore` (`windows/src/EtherBus.Service/ServiceStateStore.cs`), `UsbIpBackend.QueryHostAsync` (`windows/src/EtherBus.Service/UsbIpBackend.cs`), and `ReconcilerWorker` (`windows/src/EtherBus.Service/ReconcilerWorker.cs`) to persist IPv4/hostname `StaticPeers` (fixed `TCP 3246`/`3240`), query paired hosts over authenticated `TCP 3246` `LIST` first, and preserve legacy `TCP 3241` fallback for Android hosts
- [X] T015 [US3] Extract immutable kernel-derived `IpcPeerIdentity` (`SO_PEERCRED` `Uid`/`Gid` on Linux; elevation on Windows) in `windows/src/EtherBus.Service/IpcTransportListener.cs`, pass it through `windows/src/EtherBus.Service/NamedPipeIpcServer.cs` dispatch (which fails closed when credentials are missing), extend `IpcCommands` in `windows/src/EtherBus.Core/IpcProtocol.cs`, and strictly enforce `IpcPeerIdentity.IsAdmin` on `CreateHubPairingCode`, `RevokeHubPeer`, and `ForceDetachHubDevice`
- [X] T016 [US3] Extend `windows/src/EtherBus.Service/ControlCommandLine.cs` with `status`, `devices`, `pair` (printing 64-hex cert fingerprint + 6-digit code), `peers list|revoke`, `detach`, and `config validate` (`--json` support, strictly read-only to `/etc/etherbus/hub.json`), and package `/usr/bin/etherbus-cli` wrapper + `/etc/etherbus/hub.json.example` in `packaging/debian/build-deb.sh` (updating `packaging/debian/etherbus.service` ONLY per empirical `T001` findings)
- [X] T017 [US3] Add xUnit integration tests in `windows/tests/EtherBus.Tests/HubEndToEndClientAndIpcTests.cs` covering full `UsbIpBackend` discovery/attach/reconcile over `TCP 3246` `LIST` + Android `TCP 3241` fallback, 5-attempt pairing lockout, and concurrent root vs non-root `IpcPeerIdentity` enforcement on every admin command

**Checkpoint**: Headless Linux nodes pair cleanly with existing `v2` clients over LAN or WireGuard, and CLI/IPC privilege boundaries are proven.

---

## Phase 5: Automated HIL, Installed Client Upgrade Test & Hardware Sign-Off

**Purpose**: Prove full virtual-USB loopback HIL, build and execute a real installed `client`-only `.deb` upgrade test under running `systemd`, update docs, run adversarial review, and separate physical hardware sign-off cleanly

- [X] T018 Finalize the automated Linux VM loopback HIL suite in `scripts/hil-linux-loopback.sh` verifying CDC-ACM serial echo, `match_busid` gadget-swap protection (`mass_storage`), `/vhci_hcd.` anti-recursion on `both` role, packet-blackhole keepalive + `Reclaiming` -> `Available` recovery, daemon crash orphan cleanup, and non-root `etherbus`-group IPC denial per `quickstart.md` §4
- [X] T019 [P] Build and run an installed `client`-only `.deb` upgrade test script (`scripts/test-deb-client-upgrade.sh`) inside a `systemd`-capable VM/container verifying upgrade with no `/etc/etherbus/hub.json` and `usbip-host` unloaded, clean `etherbus.service` restart, and byte-for-byte preservation of `/var/lib/etherbus/{state.json,gamepad.key}`
- [X] T020 [P] Update `docs/LINUX.md` (and link briefly from `README.md`) documenting Linux Host mode, read-only `/etc/etherbus/hub.json`, `etherbus-cli`, the LAN/WireGuard network as the `TCP 3240` security boundary, IPv4-first scope, and the mainline `MAX_BUSID = 16` cap
- [X] T021 Run full local & VM verification (`.\dev.ps1 test-all`, `.\dev.ps1 style-check`, `.\dev.ps1 linux-docker-test`, `scripts/test-deb-client-upgrade.sh`, and `scripts/hil-linux-loopback.sh`) and record pass evidence
- [X] T022 Run an adversarial independent review of the complete Spec 002 implementation focusing on kernel fd lifetime, `match_busid` device-swap safety, keepalive blackhole behavior, `IpcPeerIdentity` boundaries, and `v2` Windows/Android regression safety
- [ ] T023 [External Hardware] Execute post-hardware acceptance gates per `quickstart.md` §5: two-machine Windows 11 (`usbip-win2`) <-> Linux host interoperability over LAN and WireGuard (`StaticPeers`, favorite reconnect, sleep/resume) plus Raspberry Pi 4B/5 (`arm64`) reboot stability with two identical FTDI/CP210x serial adapters (LAN Windows 11 <-> Raspberry Pi 4B Rev 1.4 `arm64` Debian 13 `6.18.65` pairing, HID/XInput+rumble/FT232R attach, favorite reconnect, sleep detach, Mass Storage `0x08` swap, physical Ethernet pull/restore, and full reboot stability verified; WireGuard routed `StaticPeers` and simultaneous dual identical serial adapters remain external)

---

## Dependencies & Execution Order

- **Phase 1 (`T001`)** -> Expanded kernel + installed-unit `systemd` spike runs FIRST and gates all host implementation details.
- **Phase 2 (`T002-T006`)** -> Pure functional `EtherBus.Core` foundation (`T002-T005` in parallel, then `T006`).
- **Phase 3 (`T007-T011`)** -> Config loader + startup `match_busid`/orphan reconciliation + Linux `usbip-host` exporter + keepalive `TCP 3240` listener MVP.
- **Phase 4 (`T012-T017`)** -> Exact `v2` `TCP 3246` `LIST`/locked `PAIR` server, `UsbIpBackend` query upgrade + Android fallback, `StaticPeers`, `IpcPeerIdentity` plumbing, and extended `ControlCommandLine` (`etherbus-cli`).
- **Phase 5 (`T018-T023`)** -> Full VM loopback HIL, installed `systemd` client-only `.deb` upgrade test, docs, adversarial review (`T023` explicitly separated as physical hardware sign-off).
