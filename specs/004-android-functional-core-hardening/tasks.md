# Tasks: 004-android-functional-core-hardening

## Phase 1: P0 Security & Concurrency Hardening [US1]

- [x] T001 [US1] Repoint `AndroidUpdateChecker.kt` to `daVinci2793/etherbus` and remove `REQUEST_INSTALL_PACKAGES` from `AndroidManifest.xml` (FR-001)
- [x] T002 [US1] Remove `permissiveTrustManager` (CWE-295) from `TlsSocketFactoryHelper.kt` and fail closed on invalid TLS certificates (FR-002)
- [x] T003 [US1] Add atomic `tryAcquireExclusiveDevice(busId)` in `UsbHostManager.kt` and wire into `UsbIpServerWorker.kt` (FR-003)
- [x] T004 [US1] Fix `UsbGamepadStreamManager.kt` `CoroutineStart.LAZY` race, device-absence stale-input neutralization, and call `shutdown()` + reset `leaseState` in `UsbIpServerService.stopServer()` (FR-004)
- [x] T005 [P] [US1] Expand `SecurityHardeningTest.kt` to verify `TlsSocketFactoryHelper` fail-closed context, `AndroidUpdateChecker` repo target, and stale-input neutralization rules (FR-001, FR-002, FR-004)

## Phase 2: Pure JVM Functional Core (`android:core`) [US2]

- [x] T006 [US2] Add `android:core` pure Kotlin JVM Gradle module in `android/settings.gradle.kts` and `android/core/build.gradle.kts` (FR-005)
- [x] T007 [US2] Migrate `GamepadLeaseReducer`, `XInputReportParser`, and `GamepadUdpCodec` into `android/core/src/main/kotlin/com/etherbus/core/` with zero `android.*` imports (FR-005; cites `data-model.md` `BoundGamepadSlotSpec.slotIndex`, `GamepadLeaseSnapshot.leaseExpiresAtMs`)
- [x] T007b [P] [US2] Add discriminated `CoreResult<T>` and pure `UsbStoragePolicy` (`UsbExportDecision` from `data-model.md`) to `android/core/src/main/kotlin/com/etherbus/core/` (FR-005, FR-006; Constitution Art. I.2 & III.1)
- [x] T008 [US2] Add pure JVM unit tests in `android/core/src/test/kotlin/com/etherbus/core/EtherBusCoreTest.kt` and wire `:core:test` into `dev.ps1` and `.github/workflows/ci.yml` (SC-001)

## Phase 3: Prune Dead Upstream Surface, Structured Concurrency & Release Verification [US3]

- [x] T009 [US3] Retire broken `ClientTab` from `android/app/src/main/java/com/usbanywhere/ui/AppNavHost.kt` (clean 3-tab TV rail: `Server`, `Gamepad`, `Settings`) and verify orphaned dead files (`IsochronousJitterBuffer.kt`, `FfbJitterGuard.kt`, `DualSenseAndSimRacingTest.kt`) are removed (FR-007)
- [x] T010 [P] [US3] Audit and convert remaining active unstructured `CoroutineScope(Dispatchers.IO)` fields (`MainActivity.kt` done; `UsbIpServerService.kt` done; audit `GamepadInputManager.kt` / `SunshineHandoffServer.kt`) to `SupervisorJob` with deterministic cancellation (FR-008)
- [x] T011 [P] [US3] Introduce lightweight `AppContainer` in `android/app/src/main/java/com/usbanywhere/AppContainer.kt` for explicit server/manager wiring (FR-009)
- [x] T012 [US3] Tighten `android/app/proguard-rules.pro` (remove unnecessary legacy wildcard keeps) and verify `.\dev.ps1 android-test` + `.\dev.ps1 android-publish` pass cleanly (FR-010, SC-003)
- [ ] T013 [US3] Run live NVIDIA Shield verification (deploy APK, confirm 3-tab TV rail + active PC lease sync + Adopted Storage protection) per `quickstart.md` and Constitution Article V.2 (SC-004)

## Phase 4: Convergence
- [x] T014 CRITICAL: Delegate storage-export and remote-BIND checks in `UsbHostManager.kt` and `UsbIpServerService.kt` to pure `com.etherbus.core.UsbStoragePolicy.evaluateExportPolicy` per Constitution I.1, III.1, FR-005 (partial)
- [x] T015 Add `SupervisorJob()` to remaining unstructured `CoroutineScope` fields (`GamepadInputManager.kt:37`, `SunshineHandoffServer.kt:43`, `UsbIpClient.kt:45`, `SerialBridge.kt:23`, `NsdDiscoveryHelper.kt:29`) with deterministic cancellation per FR-008 (partial)
- [x] T016 Wire `AppContainer` into `UsbIpServerService.kt` so active server/manager dependencies are explicitly constructed via `AppContainer` instead of ad-hoc lookups per FR-009 (partial)
- [x] T017 Extract pure stale-input neutralization predicate into `android:core` and add unit test coverage in `EtherBusCoreTest.kt` per FR-004, T005 (partial)
- [x] T018 Remove unused `ClientTab` / `ClientViewModel` imports from `AppNavHost.kt` per FR-007 (partial)
