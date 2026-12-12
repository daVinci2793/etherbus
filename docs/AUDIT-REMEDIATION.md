# Audit remediation

This register tracks the 36 findings from the v1.2.2 audit against baseline
`0901625`. A source change is not a release sign-off. Installation, hardware,
and release-publishing evidence are recorded separately.

Status meanings: **Open** requires implementation or an explicit design decision;
**Partial** has changes but outstanding acceptance criteria; **Verified** has
passed the applicable local checks; **External** requires an authorized release
or access to target hardware. Optional recommendations may be closed by a
documented decision with its rationale.

Every finding now has a source change or a documented disposition. Applicable
local checks are complete. The remaining gates require authorized installations,
physical/virtual Android targets, or reviewed commits and hosted release access.
No installation, publication or commit is implied by this register.

| Item | Priority | Finding | Status | Acceptance criteria / evidence |
|---|---|---|---|---|
| 1 | P1 | Durable, validated slot configuration | Verified | Validated load/update Results, visible configuration health, stale-caller protection and save-before-mount behavior. Corrupt state leaves mounted slots and the rejected source intact. |
| 2 | P1 | CI-owned signed releases | External | Exact tag/SHA gates and mandatory artifact attestations implemented. Hosted execution, attestation entitlement, Windows signing and authorized publication remain external. |
| 3 | P1 | Silent-host reconnect isolation | Verified | Internal timeout fallback, explicit failed snapshots, and per-favorite error boundaries implemented. |
| 4 | P1 | Android USB descriptor ownership | External | Worker-coordinated unshare/detach, shared raw/gamepad ownership, and deferred cleanup retain handles until users stop; physical-device teardown remains external. |
| 5 | P1 | Protected service state | External | Machine/per-user split, ACLs, and explicit key errors implemented; verify install/repair on a test machine. |
| 6 | P1 | Bounded SCM recovery | External | MSI is the sole installer; CLI/UI delegate to it. Native repair sets two five-second restarts then NONE, with rollback snapshots and fatal-worker exit supervision. Test-machine recovery acceptance remains. |
| 7 | P1 | Serialized gamepad backend lifetimes | Verified | Both adapters serialize complete operations; HIDMaestro caches its report writer, uinput owns a SafeHandle, and frame failures are rate-limited warnings. Fake-device concurrency tests pass. |
| 8 | P1 | USB/IP unlink ordering | External | Pending transitions and responses serialized; deterministic JVM regression passes; hardware conformance pending. |
| 9 | P1 | Bounded Android network work | Verified | TCP 3241 and TLS 3246 share 32 clients, 8 KiB/2.5 s requests. USB/IP: 16 clients, 5 s frames, 32 queued controls, 8 MiB data-URB budget. Per-run socket ownership closes blocked clients and rejects late sockets after stop. JVM regressions, native APK and lint pass. |
| 10 | P1 | Explicit usbip process failures | Verified | Failed snapshots prevent planning; 15 s process deadline kills the owned tree on timeout/cancellation and awaits root exit. Real child-process regression tests pass. |
| 11 | P1 | Identity-safe storage exclusion | External | Identity-bound sharing and current export policy cover raw USB/gamepad acquisition. Core/JVM tests, native APK and lint pass. Physical hotplug/storage acceptance remains. |
| 12 | P1 | Trusted privileged DLL loading | Verified | Release builds use install paths; HIDMaestro is checked against the release-pinned SHA-256 before loading, and XInput uses System32. |
| 13 | P1 | Android lint and Linux execution | Verified | CI includes Android lint, portable Linux tests, live IPC smoke, shellcheck, lintian and systemd unit validation. All applicable local gates pass. |
| 14 | P2 | Control-channel trust model | External | Pinned TLS control, one-use local pairing, private credentials, desktop/Linux pairing and revocation implemented. Pure authorization/JVM and real .NET TLS tests pass, including host isolation and re-pair alias preservation. Keystore TLS tests compile; API 26/current-API execution and interactive pairing remain external. |
| 15 | P2 | Unused Sunshine listener | Verified | Removed TCP 3242, inert handoff state and key interception. Device policy values remain compatible. Android tests, native APK and lint pass. |
| 16 | P2 | Honest controls and update status | External | Removed inactive controls; updater reports actual permission/handoff results. Android tests, native APK and lint pass. TV interaction and actual APK installation require a device. |
| 17 | P2 | Delayed Windows service startup | External | Native repair selects delayed automatic start while preserving manual/disabled settings. Startup follows old-product removal. MSI installation acceptance remains. |
| 18 | P2 | Firewall exposure | External | Private/domain, program-scoped UDP rules default to LocalSubnet with a preserved routed-peer override. The prior rule is disabled and retained transactionally for rollback. Rule migration needs test-machine acceptance. |
| 19 | P2 | Maintainer-specific defaults | Verified | Product host fields start empty and point to discovery; deployment/mirroring require an explicit device address. .NET tests and Release build pass. |
| 20 | P2 | UI polling and startup | External | Meaningful versions, cached probes, bounded readiness and owned sidecar shutdown implemented; edits retain focus. Retain bounded polling, WPF event adapters and the explicit dark palette instead of a simultaneous subscription/MVVM rewrite. Desktop interaction acceptance remains. |
| 21 | P2 | Functional boundaries | Verified | Pure protocol/policy decisions and explicit adapters retained. Architecture documents the bounded synchronized slot router and separate effect/renewal locks instead of a broad actor rewrite. |
| 22 | P2 | Linux service packaging | External | Kernel peer authorization, private state migration, bounded IPC and hardened packaging implemented. Linux suites, live authorization, lintian/shellcheck and installed-unit validation pass. Real systemd/kernel acceptance remains. |
| 23 | P2 | Linux rumble claims | Verified | IPC exposes SupportsRumble; UI reports availability. Linux remains input-only, T022 is explicitly deferred, and spec/research claims now match. |
| 24 | P2 | Android service lifecycle | External | Notification-based Android 12+ entry, restartable gamepad scopes and per-run socket cleanup implemented. JVM regressions, native APK and lint pass; real notification/TV lifecycle acceptance remains. |
| 25 | P2 | Obsolete upstream code and names | Verified | Removed unused Android client/discovery, simulated-input, multiplayer/profile/audio/WAN paths and ViGEm stub, plus stub-only tests. Preserve application/component/JNI IDs, stored settings and discovery compatibility; avoid a migration with no runtime benefit. |
| 26 | P2 | Suspend handling | External | UI and operation docs explicitly describe best-effort detach and post-resume reconciliation. Clean-release requirements call for explicit disconnect; suspend/resume acceptance needs hardware. |
| 27 | P2 | Documentation and metadata drift | Verified | Reconciled control/storage contracts, spec status and hardware claims, runtime/toolchain documentation and installer lifecycle. Removed the invalid WinGet template; generate current multi-file manifests from an approved public release using wingetcreate. |
| 28 | P2 | Supply-chain hygiene | External | Verified SHA Action/image pins, Dependabot, multi-language CodeQL, disclosure policy and CODEOWNERS added. Workflow lint passes. Private-repository capability and hosted evidence remain external. |
| 29 | P2 | Style gates | Verified | Shared EditorConfig/LF policy, dotnet format for solution and MSI shim, pinned Spotless/ktfmt, Android lint and existing shellcheck gates. Local style-check/style-fix restore the caller's environment. |
| 30 | P3 | Targeted analyzer modernization | Verified | Native lifetimes/signatures hardened; elapsed-time dead-man/PPS/rumble/lease and warning limits, thread-safe limiter, ordered rumble revocation and routing-serialized neutralization implemented. UTC-jump/concurrent-limit regressions pass. Broad JSON/logging generation deferred with rationale. |
| 31 | P3 | Test infrastructure | Verified | Supported test SDK/adapter, ephemeral listener ports, bounded waits, real child-process termination, state corruption and lifetime regressions. |
| 32 | P3 | Release footprint | Verified | Built and measured self-contained single-file, framework-dependent and shared-directory candidates. Three non-identical binary overlaps need explicit resolution. Retain the current packaging design and helper hash boundary; measurements and tradeoffs are in PACKAGING.md. |
| 33 | P3 | Repository layout | Verified | Root global.json now governs root/Docker SDK selection. Replaced F# scripts with a bounded read-only C# monitor; old key-injection/global-pktmon helpers retired. Historical windows/ paths retained with explicit platform scope. |
| 34 | P3 | Android conventions | External | JDK 21/JVM 17, dependency cleanup, entries, saveable tab state, TV focus/Back behavior and brand-aligned Material 3 theme implemented. JVM/native/R8/lint gates pass; navigation instrumentation compiles. Device execution remains external; target SDK 36 retained pending platform acceptance. |
| 35 | P3 | Protocol conformance | External | USB/IP framing/errors and random epochs/unsigned rumble sequencing corrected. Per-host runtime keys invalidate old captures across reconfiguration/restart; monotonic lease expiry and authorization revocation reject stale input. Regression tests pass; physical USB conformance remains external. |
| 36 | P3 | Linux config/state placement | Verified | Constitution 1.1.0 separates /etc configuration from /var/lib mutable state and specifies private migration. Source/key preservation, conflict rejection and interrupted migration regressions pass. |

## Existing verification

- Windows: 75 tests passed; Release solution and installer shim builds have zero
  warnings/errors. The rebuilt MSI passes WiX validation. Its database confirms
  rollback registration, late old-product removal, subsequent repair/shortcut/start
  actions and the exact helper payload hash. Read-only native device enumeration,
  .NET Framework firewall COM lookup and script `-WhatIf` checks pass.
- Android: JVM/core suites passed, including submit/unlink ordering and bounded
  TCP request regressions; debug APK built with all four configured native ABIs;
  unsigned R8 Release APK and instrumentation APK built; lint has no errors.
  Keystore/navigation instrumentation has compiled but has not run on a target.
- Linux: portable tests, including the pinned TLS and key-lifecycle regressions,
  pass in the Linux test container. Container smoke accepted a supplementary
  `etherbus` group member, rejected an unrelated user, and confirmed the group
  could not read the pairing key.
- Debian package, shellcheck, lintian error gate and installed systemd unit
  validation pass. Lintian retains the informational initial-upload/no-bug warning.
- `git diff --check` and actionlint passed.
- Both .NET formatting gates and the local `dev.ps1 style-check` pass. Android
  tests, native debug APK, lint and Spotless pass with the aligned toolchain.
- The C# monitor compiles, prints help and reads all four XInput slots for a bounded
  one-second smoke check. It does not inject controller state or change capture settings.

## Implementation decisions

- USB ownership remains with the active worker until control transfers and the
  reaper stop. A slow shutdown retains exclusive ownership and finishes cleanup
  on a daemon thread instead of freeing resources still in use.
- Storage approval is scoped to the current USB attachment, rather than a
  remembered bus ID or an automatically restored storage preference. Remote
  unsharing revokes that approval.
- The former Android Sunshine listener changed an isolated UI state; it did
  not control forwarding. Streaming handoff continues through the desktop
  service's implemented policy and stream-state path.
- The Android updater requests permission to hand a verified APK to the system
  installer. Its success state confirms that handoff, not installation success.
- `Process.Kill(entireProcessTree: true)` followed by `WaitForExitAsync` confirms
  root-process termination. .NET does not guarantee that the wait covers every
  descendant; EtherBus's supported USB/IP commands are foreground CLI tools.
- USB/IP `CLEAR_HALT` uses the native ioctl, which also resets the host toggle.
  Without native support it returns `EOPNOTSUPP`; a raw control request cannot
  safely stand in for the host-side reset.
- Linux IPC uses kernel-snapshotted supplementary groups rather than PID-based
  `/proc` inspection. Runtime feeds, migration and package behavior are documented
  in [Linux operation](LINUX.md).
- MSI owns Windows servicing; a second PowerShell copy/rollback engine would
  duplicate that responsibility. Script wrappers and UI use a local release MSI.
  The installer-only Framework 4.8 shim preserves SCM/firewall rollback state and
  bounds child-process ownership; product code remains .NET 10.
- Late upgrade sequencing preserves all five component identities and file key
  paths found in the authored v1.2.0, v1.2.1 and v1.2.2 packages. Earlier local tags
  contain no package at that path. Binary upgrade acceptance is still required.
- WiX 5.0.2 updates firewall rules by name but its rollback removes the installed
  rule rather than restoring its previous native configuration. EtherBus stages
  the original rule under a disabled backup name to preserve it completely.
- Snapshot versions represent device/configuration changes. Query timestamps and
  latency observations remain fresh without replacing unchanged UI trees.
- Kotlin formatting uses the pinned ktfmt Kotlin style through Spotless. Compiler
  toolchains use JDK 21 while Java and Kotlin emit JVM 17 bytecode. Unused
  Navigation3 and serialization-plugin declarations have been removed.
- Control mutations use standard TLS with certificate pinning and individual
  bearer credentials. Fingerprints are confirmed before a pairing code is sent;
  inspection itself sends no application data. Plaintext discovery never acts as
  a trust anchor, and legacy hosts receive no plaintext mutation fallback.
- Credentials live separately from public configuration. Android stores token
  digests and a non-exportable Keystore identity. PC credentials use the protected
  state directory; local IPC exposes public pairing metadata only.
- Per-host gamepad keys rotate at runtime boundaries and after pairing changes.
  They are delivered only over TLS and expire with their authenticated lease.
  Network renewal is separate from the short input-routing critical section.

## External acceptance

- Windows MSI installation/repair, service recovery, and Session 0 IPC require
  an authorized test installation.
- Exercise upgrade and forced failure from each previously shipped MSI, including
  disabled/manual startup, shortcut retention, firewall restoration, locked files,
  reboot-required driver setup and uninstall state retention.
- Physical USB teardown, Android TV interaction, suspend/resume, and Linux
  uinput behavior require the corresponding devices and operating systems.
- Execute Android Keystore TLS instrumentation at API 26/current API, then verify
  fingerprint-before-code interaction, credential revocation and lease ownership.
  See [Control pairing](CONTROL-PAIRING.md) for the protocol and acceptance scope.
- CI publication requires reviewed commits and an authorized release. Local
  code changes do not constitute publication or deployment.

## Primary references

- [Project constitution](../.specify/memory/constitution.md)
- [Linux USB/IP protocol](https://docs.kernel.org/usb/usbip_protocol.html)
- [Linux uinput](https://docs.kernel.org/input/uinput.html)
- [Android USB connection contract](https://developer.android.com/reference/android/hardware/usb/UsbDeviceConnection)
- [Android foreground-service restrictions](https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start)
- [Windows service hosting and recovery](https://learn.microsoft.com/dotnet/core/extensions/windows-service)
- [Native library loading](https://learn.microsoft.com/dotnet/standard/native-interop/native-library-loading)
- [Process-tree termination semantics](https://learn.microsoft.com/dotnet/api/system.diagnostics.process.kill)
- [Bounded executor queues](https://docs.oracle.com/en/java/javase/21/docs/api/java.base/java/util/concurrent/ThreadPoolExecutor.html)
- [Notification permission](https://developer.android.com/develop/ui/views/notifications/notification-permission)
- [GitHub artifact attestations](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations)
- [Filesystem Hierarchy Standard](https://refspecs.linuxfoundation.org/FHS_3.0/fhs/index.html)
- [Spotless Kotlin formatting](https://github.com/diffplug/spotless/tree/gradle/8.12.0/plugin-gradle#kotlin)
- [Kotlin JVM toolchain configuration](https://kotlinlang.org/docs/gradle-configure-project.html#gradle-java-toolchains-support)
