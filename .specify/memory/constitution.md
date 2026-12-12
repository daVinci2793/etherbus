# EtherBus Constitution

> **License & Provenance**: Hard fork and architectural continuation of `oscarlosu-lab/USBAnywhere` and `oscarlosu-lab/USBAnywhere-Android`, licensed under **GNU GPL v3.0** with full upstream attribution preserved.

---

## Core Principles

### Article I: Functional Core, Imperative Shell

1. **Pure Domain First**: All business logic (input validation, device identity matching, fail-closed `HardwareId` resolution, VHCI port reconciliation, reconnect decisions, and IPC framing) MUST live in pure, deterministic, side-effect-free modules (`<Name>.Core` on .NET 10; pure predicates/state reducers on Android).
2. **Explicit Result Types**: Domain operations MUST return explicit discriminated `Result<T>` values rather than throwing exceptions for expected failure modes (unreachable host, recycled bus ID, missing driver, invalid input).
3. **Immutable State Snapshots**: Service-to-UI state flows as versioned immutable snapshots (`ServiceSnapshot`), never shared mutable UI trees.

### Article II: Cross-Platform Least-Privilege Service Architecture (.NET 10 LTS)

1. **Strict Privilege Separation (Windows & Linux)**:
   - **Daemon (`<Name>.Service`)**: Single `.NET 10 LTS` `Microsoft.NET.Sdk.Worker` binary supporting both:
     - **Windows Service** (`Microsoft.Extensions.Hosting.WindowsServices`, Session 0, installed in ACL-protected `%ProgramFiles%\<Name>\` with quoted `binPath=`, `Automatic (Delayed Start)`, and bounded `sc.exe failure` recovery).
     - **Linux `systemd` Service** (`Microsoft.Extensions.Hosting.Systemd`, `Type=notify`, native `vhci_hcd` / `usbip` backend): administrator-authored configuration belongs under `/etc/<name>/`; service-mutated state and keys MUST use `$STATE_DIRECTORY`, defaulting to `/var/lib/<name>/`. Runtime sockets belong under `/run/<name>/`.
   - **Thin Desktop UI (`<Name>.UI`)**: Runs 100% non-elevated (`asInvoker`, zero UAC prompts during daily use). Never spawns `usbip` directly or duplicates backend logic.
   - **Portable / Non-Service Mode (Single-Backend Invariant)**: If a user opts out of system-service installation, the UI MUST NOT duplicate backend code; instead, it spawns `<Name>.Service --ephemeral --parent-pid <ui-pid>` as a managed child daemon speaking the exact same IPC protocol and exiting automatically when the UI closes.
2. **Hardened Local IPC Transport**:
   - **Windows**: Local Named Pipe (`\\.\pipe\<Name>.Control.v1`) created with `NamedPipeServerStreamAcl.Create` + `PipeOptions.FirstPipeInstance`. `LocalSystem` & `Administrators`: `FullControl`; `INTERACTIVE` (`S-1-5-4`): `PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize` (`0x0012019B`, strictly excluding `CreateNewInstance` `0x00000004`); `NETWORK` (`S-1-5-2`): explicit `Deny FullControl`.
   - **Linux**: Unix Domain Socket (`/run/<name>/control.sock`, `0660` root:`<name>` group) with `SO_PEERCRED` peer UID/GID verification.
   - **Framing**: Identical bounded 4-byte little-endian length-prefixed JSON framing (`MaxFrameBytes = 256 KB`) over `Stream` on both OSes.
3. **Session 0 Power & State Safety**:
   - Sleep/resume MUST use Win32 `PowerRegisterSuspendResumeNotification` (`DEVICE_NOTIFY_CALLBACK`), never desktop message-pump events.
   - Live VHCI port state MUST be reconciled on startup, resume, and stream transitions before replaying desired favorites.
   - Service secrets and config live in ACL-protected `%ProgramData%\<Name>\` (`SYSTEM` + `Administrators`), never cross-account `CurrentUser` DPAPI.

### Article III: Safe Defaults & Fail-Closed Device Policies

1. **Adopted Storage Protection (Android TV)**: Mass storage (`0x08`) and catalog-identified `STORAGE` devices MUST default to `isShared = false`, MUST NOT auto-prompt for USB permission, MUST NOT be leaked by TCP `3241` `LIST`, and MUST block remote `BIND` unless explicitly opted in locally on the host.
2. **Fail-Closed Reconnect**: When a host increments USB Bus IDs (e.g., dongle sleep/wake), reconnect MUST verify `HardwareId` (`VID:PID`) before attaching and MUST fail closed if a bus ID was recycled by a different device or if multiple identical devices make matching ambiguous.
3. **Serialized Mutations**: Conflicting attach/detach/stream-handoff transitions MUST be serialized (`SemaphoreSlim`) and native JNI teardowns (`UrbSession`) MUST guard against concurrent reaper threads.

### Article IV: Human-Centered UX/UI (NN/g & Platform Guidelines)

1. **Windows 11 Fluent Design (`WPF-UI`)**: Clean Slate + Fluent Blue (`#3B82F6`) palette, grouped host cards with horizontal device rows, inline direct manipulation (Attach/Detach, Favorite star), and progressive disclosure of empty/advanced sections. Zero legacy `TreeView` clutter or raw bitmap emoji prefixes.
2. **Android TV 10-Foot UI (Material 3)**: Left `NavigationRail` on TV (D-pad Left reaches navigation from any row; D-pad Down stays in list), high-density horizontal device rows, unmistakable `.tvFocusRing()` on every interactive element, English-first localization, and NN/g two-tier Progressive Disclosure on Settings.
3. **Zero Marketing Fluff**: No hype badges (e.g., `"8000 Hz READY"`), no unverified claims, no dead controls.

### Article V: Deterministic DevX & Verification

1. **Self-Contained Toolchain**: All builds and tests run via a single deterministic runner (`dev.ps1`) using `.NET 10 LTS` (`global.json`, `.slnx`, `Directory.Packages.props`, `TreatWarningsAsErrors=true` in Core/Service) and portable JDK 21 + Android SDK + `scrcpy`.
2. **Evidence Before Completion**: Every change requires passing unit tests, 0-warning Release builds, and real-environment verification (Session 0 SCM IPC test on Windows; live Shield ADB/`scrcpy` screenshot verification on Android).

## Deployment Compatibility

Linux upgrades MUST preserve existing state and pairing keys before any component can
generate replacements. Migration from the former `/etc/etherbus` state location MUST
retain a recoverable source copy, protect destination files with mode `0600`, and
stop on conflicting destination data. Root service state directories MUST use mode
`0700`; access to the IPC group MUST NOT imply access to pairing keys. This separates
runtime state from administrator-authored configuration as required by FHS 3.0.

Portable state remains per-user and separate from machine-service state. Changes to
state placement MUST document upgrade and downgrade behavior.

## Verification Evidence

Remediation records MUST distinguish source checks from installation, hardware, and
release acceptance. Unavailable hardware or unpublished artifacts MUST remain explicit
acceptance requirements. A local build MUST NOT be described as an installed or
published release.

## Governance

This constitution governs implementation decisions and reviews. Amendments MUST state
their rationale, compatibility impact, and any required migration. The worktree MUST
be reviewed before amendments are committed. Dependent documentation MUST be reconciled
as part of the implementation that adopts an amendment.

Constitution versions follow semantic versioning: incompatible principle changes
increment the major version, expanded guidance increments the minor version, and
non-semantic clarifications increment the patch version. Reviews MUST check the
applicable articles and record justified exceptions with their acceptance criteria.

**Version**: 1.1.0 | **Ratified**: 2026-12-09 | **Last Amended**: 2026-12-11
