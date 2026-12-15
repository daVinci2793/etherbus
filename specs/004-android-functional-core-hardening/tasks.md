# Tasks: 004-android-functional-core-hardening

## Phase 1: P0 Security & Concurrency Hardening [US1]

- [x] T001 [US1] Repoint updates to `daVinci2793/etherbus` and expose user-initiated APK permission/installer handoff states (FR-001)
- [x] T002 [US1] Replace unused TLS/WAN pairing stubs with a Keystore server identity and pinned TLS control authorization (FR-002)
- [x] T003 [US1] Add atomic `tryAcquireExclusiveDevice(busId)` in `UsbHostManager.kt` and wire into `UsbIpServerWorker.kt` (FR-003)
- [x] T004 [US1] Fix `UsbGamepadStreamManager.kt` `CoroutineStart.LAZY` race, device-absence stale-input neutralization, and call `shutdown()` + reset `leaseState` in `UsbIpServerService.stopServer()` (FR-004)
- [x] T005 [P] [US1] Verify updater trust, one-use pairing, authorization policy, .NET TLS pin rejection and stale-input rules (FR-001, FR-002, FR-004)
- [x] T005a [US1] Run `ControlTlsIdentityTest` on authorized API 26 and current-API Android targets; verify TV pairing/fingerprint confirmation and revocation (FR-002; verified on API 26 and TV API 36 emulators plus physical NVIDIA Shield cold-start pairing and symmetric revocation)

## Phase 2: Pure JVM Functional Core (`android:core`) [US2]

- [x] T006 [US2] Add `android:core` pure Kotlin JVM Gradle module in `android/settings.gradle.kts` and `android/core/build.gradle.kts` (FR-005)
- [x] T007 [US2] Migrate `GamepadLeaseReducer`, `XInputReportParser`, and `GamepadUdpCodec` into `android/core/src/main/kotlin/com/etherbus/core/` with zero `android.*` imports (FR-005; cites `data-model.md` `BoundGamepadSlotSpec.slotIndex`, `GamepadLeaseSnapshot.leaseExpiresAtMs`)
- [x] T007b [P] [US2] Add discriminated `CoreResult<T>` and pure `UsbStoragePolicy` (`UsbExportDecision` from `data-model.md`) to `android/core/src/main/kotlin/com/etherbus/core/` (FR-005, FR-006; Constitution Art. I.2 & III.1)
- [x] T008 [US2] Add pure JVM unit tests in `android/core/src/test/kotlin/com/etherbus/core/EtherBusCoreTest.kt` and wire `:core:test` into `dev.ps1` and `.github/workflows/ci.yml` (SC-001)

## Phase 3: Prune Dead Upstream Surface, Structured Concurrency & Release Verification [US3]

- [x] T009 [US3] Retire broken `ClientTab` from `android/app/src/main/java/com/usbanywhere/ui/AppNavHost.kt` (clean 3-tab TV rail: `Server`, `Gamepad`, `Settings`) and verify orphaned dead files (`IsochronousJitterBuffer.kt`, `FfbJitterGuard.kt`, `DualSenseAndSimRacingTest.kt`) are removed (FR-007)
- [x] T010 [P] [US3] Scope active activity/service work to its lifecycle and retire the unused input simulation and Sunshine listener (FR-008).
- [x] T011 [P] [US3] Introduce lightweight `AppContainer` in `android/app/src/main/java/com/usbanywhere/AppContainer.kt` for explicit server/manager wiring (FR-009)
- [x] T012 [US3] Tighten `android/app/proguard-rules.pro` (remove unnecessary legacy wildcard keeps) and verify `.\dev.ps1 android-test` + `.\dev.ps1 android-publish` pass cleanly (FR-010, SC-003)
- [ ] T013 [US3] Run live NVIDIA Shield verification (deploy APK, confirm 3-tab TV rail + active PC lease sync + Adopted Storage protection) per `quickstart.md` and Constitution Article V.2 (SC-004; 3-tab TV rail and active PC lease sync verified on physical NVIDIA Shield running signed R8 Release APK v2.0.0 across a 3.5+ hour 2-player session; physical Adopted Storage hotplug acceptance remains open per `docs/AUDIT-REMEDIATION.md` item 11)

## Phase 4: Convergence

- [x] T014 CRITICAL: Delegate storage-export and remote-BIND checks in `UsbHostManager.kt` and `UsbIpServerService.kt` to pure `com.etherbus.core.UsbStoragePolicy.evaluateExportPolicy` per Constitution I.1, III.1, FR-005 (partial)
- [x] T015 Retire unreferenced Android client/discovery, simulated input, multiplayer, profile, audio and WAN helpers and their stub-only tests. Preserve the active server, physical USB capture and protocol tests.
- [x] T016 Wire `AppContainer` into `UsbIpServerService.kt` so active server/manager dependencies are explicitly constructed via `AppContainer` instead of ad-hoc lookups per FR-009 (partial)
- [x] T017 Extract pure stale-input neutralization predicate into `android:core` and add unit test coverage in `EtherBusCoreTest.kt` per FR-004, T005 (partial)
- [x] T018 Remove unused `ClientTab` / `ClientViewModel` imports from `AppNavHost.kt` per FR-007 (partial)
- [x] T019 Execute `AppNavigationTest` on an authorized Android target and confirm TV focus, restored tab selection and pairing dialogs against the EtherBus dark palette. (Verified on API 26 and TV API 36 emulators plus physical NVIDIA Shield 10-foot Material 3 UI.)
