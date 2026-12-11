# Tasks: 004-android-functional-core-hardening

## Phase 1: P0 Security & Concurrency Hardening
- [x] T001 Repoint `AndroidUpdateChecker.kt` to `daVinci2793/etherbus` and remove `REQUEST_INSTALL_PACKAGES` from `AndroidManifest.xml`
- [x] T002 Remove `permissiveTrustManager` (CWE-295) from `TlsSocketFactoryHelper.kt` and fail closed on invalid TLS certificates
- [x] T003 Add atomic `tryAcquireExclusiveDevice(busId)` in `UsbHostManager.kt` and wire into `UsbIpServerWorker.kt`
- [x] T004 Fix `UsbGamepadStreamManager.kt` `CoroutineStart.LAZY` race, device-absence stale-input neutralization, and call `shutdown()` + reset `leaseState` in `UsbIpServerService.stopServer()`
- [x] T005 Add unit tests covering TLS fail-closed behavior and stale-input/lease teardown

## Phase 2: Pure JVM Functional Core (`android:core`)
- [ ] T006 Add `android:core` pure Kotlin JVM Gradle module (`settings.gradle.kts`, `core/build.gradle.kts`)
- [ ] T007 Migrate `GamepadLeaseReducer`, `XInputReportParser`, `GamepadUdpCodec`, and `UsbCategoryClassifier` into `android:core` with zero `android.*` imports
- [ ] T008 Migrate & expand pure JVM unit tests in `android/core/src/test`

## Phase 3: Prune Dead Upstream Surface & Structured Concurrency
- [ ] T009 Retire broken `ClientTab` from `AppNavHost.kt` and remove dead orphaned files (`IsochronousJitterBuffer.kt`, `FfbJitterGuard.kt`, legacy simulator/audio bloat)
- [ ] T010 Replace raw `CoroutineScope(Dispatchers.IO)` in `MainActivity.kt` and `UsbIpServerService.kt` with `SupervisorJob` scopes cancelled in `onDestroy()`
- [ ] T011 Tighten `android/app/proguard-rules.pro` and run full `./gradlew testDebugUnitTest assembleRelease` verification
