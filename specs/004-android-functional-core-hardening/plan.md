# Implementation Plan: Android Functional-Core Refactor & Security Hardening

**Spec**: `specs/004-android-functional-core-hardening/spec.md`
**Branch**: `004-android-functional-core-hardening`

## Phase 1: P0 Critical & High Security / Concurrency Fixes (Immediate)

- `AndroidUpdateChecker.kt` + `AndroidManifest.xml`: Use `daVinci2793/etherbus` and an explicit user-initiated permission/installer handoff.
- `ControlTlsIdentity.kt`: Use an Android Keystore TLS identity. Desktop/Linux clients confirm and pin its certificate before sending a pairing code or bearer credential. Remove unused WAN token and TLS client stubs.
- `UsbHostManager.kt` + `UsbIpServerWorker.kt`: Add synchronized `tryAcquireExclusiveDevice(busId)` so concurrent `OP_REQ_IMPORT` requests are atomic.
- `UsbGamepadStreamManager.kt` + `UsbIpServerService.kt`: Fix `CoroutineStart.LAZY` registration race, call `shutdown()` + reset `leaseState` in `stopServer()`, and verify device presence on sustained read failures so held inputs neutralize cleanly.

## Phase 2: Pure JVM Functional Core (`android:core`)

- Add Gradle JVM library module `android/core` (`settings.gradle.kts`, `core/build.gradle.kts`, zero `android.*` imports).
- Move `GamepadLeaseState.kt`, `GamepadUdpCodec`, `XInputReportParser`, and `UsbCategoryClassifier` into `android/core` with full JUnit test suite (`./gradlew :core:test`).

## Phase 3: Prune Dead Upstream Surface & Structured Concurrency

- Remove broken `ClientTab` from `AppNavHost.kt` (until real Android client URB forwarding exists) and delete orphaned `IsochronousJitterBuffer.kt`, `FfbJitterGuard.kt`, and unused legacy simulator/audio/handoff bloat.
- Tighten `proguard-rules.pro` and replace raw `CoroutineScope(Dispatchers.IO)` in `MainActivity.kt` and `UsbIpServerService.kt` with lifecycle-bound `SupervisorJob` scopes cancelled on destroy.
- Verify with `./gradlew testDebugUnitTest assembleRelease` and confirm reduced APK size + zero regressions.
