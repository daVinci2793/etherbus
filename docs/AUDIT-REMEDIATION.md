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
local checks are complete. Windows installation and Android emulator acceptance
have begun; their observed results are recorded below. Physical-device, repair,
recovery and hosted release gates remain separate.

| Item | Priority | Finding | Status | Acceptance criteria / evidence |
|---|---|---|---|---|
| 1 | P1 | Durable, validated slot configuration | Verified | Validated load/update Results, visible configuration health, stale-caller protection and save-before-mount behavior. Corrupt state leaves mounted slots and the rejected source intact. |
| 2 | P1 | CI-owned signed releases | Partial | Exact tag/SHA gates, atomic Draft-then-Publish, immutable releases, and public SLSA Build L2 `actions/attest` verified live on public `v2.1.0` (`gh attestation verify` passed on MSI, Burn Setup EXE, and signed Android APK). Windows Authenticode and Debian APT signing remain deferred in Spec 003. |
| 3 | P1 | Silent-host reconnect isolation | Verified | Internal timeout fallback, explicit failed snapshots, and per-favorite error boundaries implemented. |
| 4 | P1 | Android USB descriptor ownership | External | Worker-coordinated unshare/detach, shared raw/gamepad ownership, and deferred cleanup retain handles until users stop; physical-device teardown remains external. |
| 5 | P1 | Protected service state | Verified | Upgrade and both startup-mode repairs preserve private machine state. The protected root is SYSTEM-owned, existing files retain trusted Administrators ownership, and non-elevated reads of state and key are denied. |
| 6 | P1 | Bounded SCM recovery | Verified | Native query confirms restart after five seconds, restart after five seconds, then NONE, with a one-day reset. Verified on both the main PC (single recovery in 5.42 s) and a disposable Windows 11 IoT Enterprise LTSC VM (strikes 1 and 2 recovered automatically in ~6 s; strike 3 exhausted the budget and stayed Stopped). |
| 7 | P1 | Serialized gamepad backend lifetimes | Verified | Both adapters serialize complete operations; HIDMaestro caches its report writer, uinput owns a SafeHandle, and frame failures are rate-limited warnings. Fake-device concurrency tests pass. |
| 8 | P1 | USB/IP unlink ordering | External | Pending transitions and responses serialized; deterministic JVM regression passes; hardware conformance pending. |
| 9 | P1 | Bounded Android network work | Verified | TCP 3241 and TLS 3246 share 32 clients, 8 KiB/2.5 s requests. USB/IP: 16 clients, 5 s frames, 32 queued controls, 8 MiB data-URB budget. Per-run socket ownership closes blocked clients and rejects late sockets after stop. JVM regressions, native APK and lint pass. |
| 10 | P1 | Explicit usbip process failures | Verified | Failed snapshots prevent planning; 15 s process deadline kills the owned tree on timeout/cancellation and awaits root exit. Real child-process regression tests pass. |
| 11 | P1 | Identity-safe storage exclusion | External | Identity-bound sharing and current export policy cover raw USB/gamepad acquisition. Core/JVM tests, native APK and lint pass. Physical hotplug/storage acceptance remains. |
| 12 | P1 | Trusted privileged DLL loading | Verified | Release builds use install paths; HIDMaestro is checked against the release-pinned SHA-256 before loading, and XInput uses System32. |
| 13 | P1 | Android lint and Linux execution | Verified | CI includes Android lint, portable Linux tests, live IPC smoke, shellcheck, lintian and systemd unit validation. All applicable local gates pass. |
| 14 | P2 | Control-channel trust model | Partial | Pinned TLS control, one-use local pairing, private credentials, desktop/Linux pairing and symmetric revocation implemented. Pure authorization/JVM and real .NET TLS tests pass, including host isolation, VERIFY auto-clear and re-pair alias preservation. Keystore TLS runs on API 26 and TV API 36, including signed-release listeners, pass. Physical Shield cold-start fingerprint confirmation, pairing, and Shield-side revocation with automatic Windows cleanup passed; multi-PC lease contention remains. |
| 15 | P2 | Unused Sunshine listener | Verified | Removed TCP 3242, inert handoff state and key interception. Device policy values remain compatible. Android tests, native APK and lint pass. |
| 16 | P2 | Honest controls and update status | External | Removed inactive controls; updater reports actual permission/handoff results. Android tests, native APK and lint pass. TV interaction and actual APK installation require a device. |
| 17 | P2 | Delayed Windows service startup | Verified | The service starts automatically after reboot and restores both saved slots. Late failure restores the original SCM configuration. Manual repair preserves Manual and starts the service; Disabled repair preserves Disabled and leaves it stopped. |
| 18 | P2 | Firewall exposure | Partial | Upgrade and repair preserve the exact routed-peer override for installer-owned Private/Domain UDP 3245 rules; forced rollback restores the original firewall. The separately managed Public exception is active only for the Shield-to-PC gamepad flow and installed service. Other historical upgrade paths remain. |
| 19 | P2 | Maintainer-specific defaults | Verified | Product host fields start empty and point to discovery; deployment/mirroring require an explicit device address. .NET tests and Release build pass. |
| 20 | P2 | UI polling and startup | Verified | Meaningful versions, cached probes, bounded readiness and owned sidecar shutdown implemented; edits retain focus. Installed navigation, single-backend use, Fluent two-step pairing, Gamepads slot management, and live editing under controller traffic passed. Queuing the final Close on the dispatcher fixes reentrant shutdown; installed builds pass repeated immediate and polling close cycles with exit code zero and no crash events. |
| 21 | P2 | Functional boundaries | Verified | Pure protocol/policy decisions and explicit adapters retained. Architecture documents the bounded synchronized slot router and separate effect/renewal locks instead of a broad actor rewrite. |
| 22 | P2 | Linux service packaging | Verified | Kernel peer authorization, private state migration, bounded IPC and hardened packaging implemented. Linux suites, live authorization, lintian/shellcheck and installed-unit validation pass. Real Debian 12 (kernel 6.1, systemd) Hyper-V acceptance passed: `.deb` install, `ProtectSystem=strict`, `/etc/etherbus` migration + `0644->0600` legacy key tightening, `/usr/bin/etherbus-service` CLI, supplementary `etherbus` group IPC + key denial, live `/dev/uinput` Xbox 360 device creation (`js1`/`event2`), `usbip port`, disable-preserving reinstall, and `apt purge`. Native `arm64` acceptance passed on a physical Raspberry Pi 4B Rev 1.4 (Debian 13 `aarch64`, kernel `6.18.65+rpt-rpi-v8`, `systemd`): `arm64` `.deb` install and upgrade, `ProtectSystem=strict`, `SO_PEERCRED` root vs `etherbus`-group enforcement, `0700`/`0600` key denial, live `usbip-host` export to Windows 11 (`usbip-win2`) across HID mouse, XInput gamepad with rumble, and FT232R USB UART (`COM`), Mass Storage `0x08` device-swap denial (`STUB_BUSID_REMOV`), physical Ethernet pull/restore keepalive recovery, full reboot stability (`usbip-host`/`vhci-hcd`/`uinput` autoload), and live `aarch64` `/dev/uinput` (`EV_FF` + batched 20-event `write()`). |
| 23 | P2 | Linux rumble claims | Verified | IPC exposes SupportsRumble; UI reports availability. Linux `/dev/uinput` now implements `EV_FF` (`FF_RUMBLE`) upload/erase/playback backed by pure `UinputForceFeedbackState` with Clang-verified `x86_64`/`aarch64` UAPI structs, and spec/docs match. |
| 24 | P2 | Android service lifecycle | External | Notification-based Android 12+ entry, restartable gamepad scopes and per-run socket cleanup implemented. JVM regressions, native APK and lint pass; real notification/TV lifecycle acceptance remains. |
| 25 | P2 | Obsolete upstream code and names | Verified | Removed unused Android client/discovery, simulated-input, multiplayer/profile/audio/WAN paths and ViGEm stub, plus stub-only tests. Preserve application/component/JNI IDs, stored settings and discovery compatibility; avoid a migration with no runtime benefit. |
| 26 | P2 | Suspend handling | External | UI and operation docs explicitly describe best-effort detach and post-resume reconciliation. Clean-release requirements call for explicit disconnect; suspend/resume acceptance needs hardware. |
| 27 | P2 | Documentation and metadata drift | Verified | Reconciled control/storage contracts, spec status and hardware claims, runtime/toolchain documentation and installer lifecycle. Removed the invalid WinGet template; generate current multi-file manifests from an approved public release using wingetcreate. |
| 28 | P2 | Supply-chain hygiene | Verified | Verified SHA Action/image pins, Dependabot across all 4 ecosystems, multi-language CodeQL (`csharp`, `java-kotlin`, `c-cpp` all passing on public `main`), Secret Scanning + Push Protection, Private Vulnerability Reporting, Immutable Releases, `Protect main` + `Protect release tags` rulesets, and `CODEOWNERS` active and verified on `daVinci2793/etherbus`. |
| 29 | P2 | Style gates | Verified | Shared EditorConfig/LF policy, dotnet format for solution and MSI shim, pinned Spotless/ktfmt, Android lint and existing shellcheck gates. Local style-check/style-fix restore the caller's environment. |
| 30 | P3 | Targeted analyzer modernization | Verified | Native lifetimes/signatures hardened; elapsed-time dead-man/PPS/rumble/lease and warning limits, thread-safe limiter, ordered rumble revocation and routing-serialized neutralization implemented. UTC-jump/concurrent-limit regressions pass. Broad JSON/logging generation deferred with rationale. |
| 31 | P3 | Test infrastructure | Verified | Supported test SDK/adapter, ephemeral listener ports, bounded waits, real child-process termination, state corruption and lifetime regressions. |
| 32 | P3 | Release footprint | Verified | Built and measured self-contained single-file, framework-dependent and shared-directory candidates. Three non-identical binary overlaps need explicit resolution. Retain the current packaging design and helper hash boundary; measurements and tradeoffs are in PACKAGING.md. |
| 33 | P3 | Repository layout | Verified | Root global.json now governs root/Docker SDK selection. Replaced F# scripts with a bounded read-only C# monitor; old key-injection/global-pktmon helpers retired. Historical windows/ paths retained with explicit platform scope. |
| 34 | P3 | Android conventions | External | JDK 21/JVM 17, dependency cleanup, entries, saveable tab state, TV focus/Back behavior and brand-aligned Material 3 theme implemented. JVM/native/R8/lint gates pass. API 26 and TV API 36 instrumentation passes after fixing the initial rail-focus request to wait for layout; D-pad selection, Back-to-rail and restored focus are covered. Physical TV lifecycle acceptance remains. |
| 35 | P3 | Protocol conformance | External | USB/IP framing/errors and random epochs/unsigned rumble sequencing corrected. Per-host runtime keys invalidate old captures across reconfiguration/restart; monotonic lease expiry and authorization revocation reject stale input. Regression tests pass; physical USB conformance remains external. |
| 36 | P3 | Linux config/state placement | Verified | Constitution 1.1.0 separates /etc configuration from /var/lib mutable state and specifies private migration. Source/key preservation, conflict rejection and interrupted migration regressions pass. |

## Existing verification

- Windows: 75 tests passed; Release solution and installer shim builds have zero
  warnings/errors. The rebuilt MSI passes WiX validation. Its database confirms
  rollback registration, late old-product removal, subsequent repair/shortcut/start
  actions and the exact helper payload hash. Read-only native device enumeration,
  .NET Framework firewall COM lookup and script `-WhatIf` checks pass.
- Actual Windows setup exposed two custom-action bootstrap defects: legacy CLR
  activation failed before the transaction, followed by an x86 native wrapper
  loading x64 managed actions. The shim now explicitly enables CLR 4 activation
  and packages the x64 DTF wrapper. Embedded MSI architecture and runtime
  configuration were checked before repeating setup.
- A deliberate deferred failure after service startup exercised rollback from
  the published v1.2.2 installation. Original application/state hashes, SCM
  configuration, product registration, firewall rules and shortcut bytes were
  restored. Driver inventory, pending file-renames and VM states were unchanged.
- The clean v1.2.2.1 acceptance upgrade committed and returned `3010`
  (`ERROR_SUCCESS_REBOOT_REQUIRED`), with automatic reboot suppressed.
  All 15 installed payload files match the candidate. The service is running in
  Session 0, uses delayed automatic startup, and answers non-elevated IPC with
  both configured Xbox 360 slots ready and idle. Protected state denies
  non-elevated reads. The installer rules are restricted to Private/Domain and
  the approved peer; the existing Public network classification is unchanged.
  Pending file-renames, driver inventory and VM states still match the baseline.
  Native SCM inspection confirms the bounded three-action recovery policy; the
  advertised Start menu shortcut resolves through MSI to the installed UI.
  Installer event 1038 attributes the restart request to files in use, while the
  driver action's reboot marker is zero. After the manual restart all 15 files
  still match, the service reports both slots ready, and standard-user state
  reads remain denied. The installed desktop opens and navigates all three
  pages without elevation or spawning a second backend. Its close operation
  subsequently proved faulty: the process-exit check accepted an unhandled
  exception as successful shutdown. Runtime events identify a reentrant
  `Close()` call while the first `Closing` event is still executing.
- Desktop shutdown now queues the final close on the dispatcher, allowing the
  canceled `Closing` event to return even when cleanup completes synchronously.
  The lifecycle regression rejects the original installed build with exit code
  `-532462766`. The corrected build and self-contained publish pass immediate
  and polling-active close checks. The replacement v1.2.2.2 acceptance MSI
  installs with exit zero, preserves state and routed-peer firewall scope, and
  leaves driver inventory, VM states and pending file-renames unchanged.
  Ten closes of the corrected installed UI exit zero within 247 ms, with no
  matching crash events; the existing service and both slots remain healthy.
  Reproduce with `windows\scripts\Test-DesktopLifecycle.ps1` as documented in
  [Packaging](PACKAGING.md).
- Android: JVM/core suites passed, including submit/unlink ordering and bounded
  TCP request regressions; debug APK built with all four configured native ABIs;
  unsigned R8 Release APK and instrumentation APK built; lint has no errors.
  Keystore/navigation instrumentation executed on API 26 and Android TV API 36
  emulators. API 26 passed TLS 1.2 and both navigation tests; unsupported TLS 1.3
  was skipped. TV API 36 passed all four tests, including TLS 1.3. Navigation
  covers initial focus, D-pad selection, Back-to-rail and saved-state restoration.
  The initial focus request now runs once after rail layout; the earlier request
  returned false even with a focused window and keyboard input mode.
- The signed, minified Android release also launched and started its foreground
  service on API 26 and TV API 36. A .NET client completed TLS 1.2 against both
  real control listeners and TLS 1.3 against TV API 36. TV service stop rejected
  the next handshake; restart accepted both protocols with the same Keystore
  certificate. These checks used isolated emulators without physical USB devices.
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
- Physical Shield gamepad acceptance captured 16,764 peer-scoped UDP datagrams
  during the controller exercise. The Shield sent 7,561 state frames, two
  heartbeats and one disconnect for slot 1; slot 2 sent 8,983 state frames,
  214 heartbeats and one disconnect. For each slot, the observed sequence was
  continuous from 1 through the final packet, with no gaps, duplicates or
  backwards transitions. Windows sent two rumble frames, one per slot.
  Npcap and interface drop counters were both zero. Windows XInput slots 0 and 1
  recorded 452 and 418 state transitions. After translating XInput button flags
  to EtherBus's canonical mask, every recorded XInput state value appeared in
  the corresponding UDP slot's captured input frames. The user observed both
  controllers' startup vibration when undocking and the white controller
  indicating Player 1. Startup vibration was not a dedicated routed-rumble
  test; the two outgoing rumble frames were captured, one per slot. This
  confirms the exercised input path through the Windows capture and XInput
  state, not delivery beyond those points. The PCAP and XInput log remain in the
  session-local acceptance folder and are not repository artifacts.
- A live Shield stream showed routed rumble failing on the PC side.
  `XInputSetState` succeeded on both virtual controllers, but no rumble frames
  left UDP 3245. HIDMaestro reports XInput vibration as a 5-byte XUSB packet
  with the motors at bytes 2 and 3, while the backend accepted only the 8-byte
  USB output layout. The backend now decodes each output source by its own
  layout and logs the first unrecognized output per slot. Installed v1.2.2.3
  then sent rumble frames to the correct slots, but the 30 Hz limiter dropped
  a start command arriving within 33 ms of the preceding stop. The limiter now
  coalesces updates within each interval and sends the latest level when the
  interval elapses; stops are sent immediately and discard pending levels.
  Installed v1.2.2.4 passed its upgrade checks, and an announced pattern of
  three Player 1 pulses, one Player 2 low-frequency pulse and one simultaneous
  pulse produced exactly the expected on/off frames, with the first pulse
  delayed 40 ms. A follow-up isolated test sent two full-strength pulses only
  to slot 2 and one long pulse only to slot 1. Each player felt only their own
  controller's pattern: slot 1 is an 8BitDo Ultimate Wireless (`2dc8:3106`)
  and slot 2 an 8BitDo Ultimate 2 for PC (`2dc8:310b`). Repeating the original
  pattern with both controllers in hand confirmed every step, including the
  low-frequency-only pulse on slot 2.
- On the same-clock acceptance capture, the time from a frame reaching the PC
  to its state appearing in Windows XInput had a median of 5.1 ms (slot 1) and
  3.0 ms (slot 2), with a 99th percentile of 16 ms and 14 ms. The observer
  polled XInput every 10 ms, so these values are dominated by sampling
  resolution; the fastest observations were 1.8 ms and 2.0 ms. HMAC-SHA256
  verification of one frame costs 0.83 µs on the acceptance PC, about 0.08% of
  one core at 1,000 frames per second. Its 16-byte tag adds 0.13 µs of
  serialization time per frame at 1 Gbit/s.
- Second-pass remediation, Fluent/Material 3 pairing & Gamepads UX overhaul,
  and live acceptance on `feature/audit-remediation` resolved additional
  edge-case defects and split oversized imperative shells: `.NET` IPC
  transport, snapshot state, and rumble dispatch were extracted from
  `NamedPipeIpcServer` and `GamepadSlotWorker`; `MainWindow.xaml.cs` was split
  into `SidecarManager`, `UiElementFactory`, `PairHostDialog`, `ConfirmDialog`,
  and partial view files; Android discovery/control listeners, ownership
  coordination, stream orchestration, and URB helpers were extracted from
  `UsbIpServerService` and `UrbSession`. Symmetric revocation (`VERIFY` over
  pinned TLS + `ForgetIfTokenMatches`, EOF-safe TLS inspection, dismissible
  and auto-expiring rejection banners) and explicit Gamepad slot management
  (`+ Add Slot`, Move Up/Down, targeted Remove, Devices one-click opt-in) were
  verified live end to end on Windows (`1.2.2.9` MSI upgrade) and the physical
  NVIDIA Shield (`versionCode=10202`). Final local gates pass: 134 Windows
  `.NET` tests, 129 Linux container `.NET` tests, Android JVM tests,
  `dev.ps1 style-check` (dotnet format, Spotless, Android lint), 0-warning
  `.NET` Release + ReadyToRun publish, WiX v5 MSI build/ICE validation,
  Debian `shellcheck`/`lintian`/`systemd-analyze` checks, live Linux Unix IPC
  authorization smoke, signed R8 Android Release APK assembly, and Android TV
  API 36 emulator instrumentation (`ControlTlsIdentityTest` and
  `AppNavigationTest`). Installed `1.2.2.9` confirmed Session 0 delayed
  auto-start, bounded 2x 5s SCM recovery, non-elevated denial on `state.json`,
  `gamepad.key`, and `controllers.json`, and intact Private/Domain/Public
  firewall rules with zero leftover backups. Hosted CI/CodeQL, disposable
  v1.2.0/v1.2.1 MSI upgrade/recovery exhaustion, real Linux host acceptance,
  and optional USB drive/mouse hotplug remain tracked as external gates.
- Real Debian 12 (`6.1.0-58-amd64`) Hyper-V VM acceptance verified the `.deb`
  package end to end on real `systemd` and Linux kernel modules (`uinput`,
  `vhci-hcd`): `dotnet-runtime-10.0` (`10.0.16`) per `docs/LINUX.md`, legacy
  `/etc/etherbus` migration to `/var/lib/etherbus` (`0700`/`0600`) with SHA-256
  completion record and `0644->0600` legacy key tightening, active `systemd`
  service under `ProtectSystem=strict`, `/usr/bin/etherbus-service` CLI,
  supplementary `etherbus` group acceptance vs unrelated-user rejection and key
  confidentiality, live `/dev/uinput` virtual gamepad creation (`EtherBus
  Virtual Pad 1` on `js1`/`event2`, `supportsRumble: false`), live `usbip port`
  via `GetSnapshot` (`portEnumerationError: null`), disable-preserving
  reinstall, and clean `apt purge`.
- Disposable Windows 11 IoT Enterprise LTSC 2024 (`10.0.26100`) Hyper-V VM
  acceptance caught that `usbip-win2` (`devnode.exe`, `usbip.exe`,
  `libusbip.dll`) dynamically requires Microsoft Visual C++ 2015-2022
  Redistributable (x64, including `msvcp140_atomic_wait.dll`), failing cold
  installs with `0xC0000135` when absent. `Package.wxs` now validates the
  VC++ x64 runtime upfront in a `<Launch>` condition with install guidance,
  and WinGet docs declare `Microsoft.VCRedist.2015+.x64`. With VC++ x64
  installed (`v14.44.35211.00`), all five disposable Windows 11 suites passed:
  cold first-time `1.2.2.9` install (exit `0`, delayed Session 0 service
  running, `USBip 3.X Emulated Host Controller` created in PnP, Private and
  Domain firewall rules, protected `%ProgramData%\EtherBus` SDDL), clean
  uninstall retaining `%ProgramData%\EtherBus`, historical `v1.2.0` ->
  `1.2.2.9` upgrade (exit `0`, zero leftover firewall backups), historical
  `v1.2.1` -> `1.2.2.9` upgrade (exit `0`, zero leftover firewall backups),
  and full 3-strike SCM recovery exhaustion (strikes 1 and 2 recovered in ~6 s;
  strike 3 stayed `Stopped`). Native `arm64` `.deb` execution and physical USB
  storage/mouse hotplug remain tracked as external gates.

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

- Verify full recovery-budget exhaustion on a disposable Windows target and
  desktop editing with live device traffic. Manual and Disabled repair and
  the first live SCM recovery restart passed on the installed candidate.
- Exercise upgrade and forced failure from each previously shipped MSI, including
  disabled/manual startup, shortcut retention, firewall restoration, locked files,
  reboot-required driver setup and uninstall state retention.
- Physical USB teardown, Android TV interaction, suspend/resume, and Linux
  uinput behavior require the corresponding devices and operating systems.
- Verify physical-device credential revocation and lease ownership. Shield
  fingerprint-before-code confirmation and pairing have passed.
  See [Control pairing](CONTROL-PAIRING.md) for the protocol and acceptance scope.
- CI publication requires reviewed commits and an authorized release. Local
  code changes do not constitute publication or deployment.

## Primary references

- [Project constitution](../.specify/memory/constitution.md)
- [Linux USB/IP protocol](https://docs.kernel.org/usb/usbip_protocol.html)
- [Linux uinput](https://docs.kernel.org/input/uinput.html)
- [Android USB connection contract](https://developer.android.com/reference/android/hardware/usb/UsbDeviceConnection)
- [Android foreground-service restrictions](https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start)
- [Compose layout-position callback](https://developer.android.com/reference/kotlin/androidx/compose/ui/layout/OnGloballyPositionedModifier)
- [Windows service hosting and recovery](https://learn.microsoft.com/dotnet/core/extensions/windows-service)
- [Windows Installer reboot results](https://learn.microsoft.com/windows/win32/msi/system-reboots)
- [Windows Installer reboot logging](https://learn.microsoft.com/windows/win32/msi/logging-of-reboot-requests)
- [Windows Installer event definitions](https://learn.microsoft.com/windows/win32/msi/event-logging)
- [WPF Closing and reentrant Close restrictions](https://learn.microsoft.com/dotnet/api/system.windows.window.closing)
- [WPF dispatcher asynchronous invocation](https://learn.microsoft.com/dotnet/api/system.windows.threading.dispatcher.begininvoke)
- [Native library loading](https://learn.microsoft.com/dotnet/standard/native-interop/native-library-loading)
- [Process-tree termination semantics](https://learn.microsoft.com/dotnet/api/system.diagnostics.process.kill)
- [Bounded executor queues](https://docs.oracle.com/en/java/javase/21/docs/api/java.base/java/util/concurrent/ThreadPoolExecutor.html)
- [Notification permission](https://developer.android.com/develop/ui/views/notifications/notification-permission)
- [GitHub artifact attestations](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations)
- [Filesystem Hierarchy Standard](https://refspecs.linuxfoundation.org/FHS_3.0/fhs/index.html)
- [Spotless Kotlin formatting](https://github.com/diffplug/spotless/tree/gradle/8.12.0/plugin-gradle#kotlin)
- [Kotlin JVM toolchain configuration](https://kotlinlang.org/docs/gradle-configure-project.html#gradle-java-toolchains-support)
