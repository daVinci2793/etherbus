# Feature Specification: Android Functional-Core Refactor & Security Hardening

**Feature Branch**: `004-android-functional-core-hardening`
**Created**: 2026-12-10
**Status**: In Progress (Prioritized ahead of Spec 002/003)

## Problem Statement

While Windows (`EtherBus.Core` + `EtherBus.Service` + `EtherBus.UI`) was refactored into a pure functional core and least-privilege imperative shell, `android/` remains ~80% legacy `USBAnywhere-Android` monolith with 23 global `object` singletons, 7 unstructured `CoroutineScope(Dispatchers.IO)` leaks, broken/dead upstream features (`ClientTab`, fake gamepad simulator, `IsochronousJitterBuffer`, `FfbJitterGuard`, `UsbAudioBridge`), and critical security/concurrency defects caught by adversarial audit.

## User Stories & Acceptance Criteria

### US1 - Eliminate Critical & High Security / Reliability Defects (Priority: P0)
1. **Supply-Chain Hardening**: Remove upstream `oscarlosu-lab/USBAnywhere-Android` update target from `AndroidUpdateChecker.kt` (repoint to `daVinci2793/etherbus`) and drop `REQUEST_INSTALL_PACKAGES` from `AndroidManifest.xml` (updates are managed by Obtainium / ADB).
2. **Fail-Closed TLS (`OWASP MASVS-NETWORK-1`, `RFC 8446`)**: Delete `permissiveTrustManager` from `TlsSocketFactoryHelper.kt`; default TLS contexts MUST use platform trust anchors or explicit SHA-256 certificate pinning.
3. **Atomic USB Handle Ownership**: Replace check-then-open TOCTOU in `UsbIpServerWorker.kt` + `UsbHostManager.kt` with atomic `tryAcquireExclusiveDevice(busId)` so two concurrent `OP_REQ_IMPORT` workers can never share or close one `UsbDeviceConnection`.
4. **Gamepad Stream Safety & Lifecycle Hygiene**:
   - Eliminate `reconcileDevices()` fast-exit race using `CoroutineStart.LAZY` before inserting into `activeStreams`.
   - Call `gamepadStreamManager.shutdown()` and reset `leaseState` inside `UsbIpServerService.stopServer()`.
   - Detect physically absent/failed USB devices during `runDeviceStreamLoop` so a stalled/disconnected dongle neutralizes immediately instead of replaying held inputs.

### US2 - Pure Kotlin Functional Core Module (`android:core`) (Priority: P1)
1. Extract pure, Android-free domain logic into a standalone JVM Gradle module (`android/core`) with zero `android.*` imports:
   - `GamepadLeaseReducer` & immutable lease/telemetry models
   - `GamepadUdpCodec` (56-byte input / 36-byte rumble HMAC-SHA256)
   - `XInputReportParser` (20-byte XInput USB report decoder)
   - `UsbCategoryClassifier` & device export/storage safety policy rules
2. Achieve 100% JVM unit test coverage of pure reducers, parsers, and policies without Android mocks.

### US3 - Prune Dead Upstream Surface & Modernize Imperative Shell (Priority: P2)
1. Retire broken/unimplemented legacy UI & dead modules (`ClientTab` dummy byte-discarding loop, `GamepadInputManager` fake simulator, `MultiplayerHubManager`, `IsochronousJitterBuffer`, `FfbJitterGuard`, `UsbAudioBridge`, `SunshineHandoffServer`) and tighten `proguard-rules.pro` so R8 strips unused code.
2. Replace unstructured `CoroutineScope(Dispatchers.IO)` fields with lifecycle-bound `SupervisorJob` scopes cancelled deterministically in `onDestroy()`.
3. Replace remaining global mutable singletons with an explicit `AppContainer` constructor-injected graph.

## Normative & Informative References
- **Android Guide to App Architecture (MAD)**: <https://developer.android.com/topic/architecture>
- **Kotlin Structured Concurrency**: <https://kotlinlang.org/docs/coroutines-basics.html#structured-concurrency>
- **OWASP MASVS (`MASVS-NETWORK-1`, `MASVS-PLATFORM-1`)**: <https://mas.owasp.org/MASVS/>
- **Azure Well-Architected Framework (Security & Reliability)**: <https://learn.microsoft.com/en-us/azure/well-architected/>
- **RFC 8446 (TLS 1.3)** & **RFC 2104 (HMAC)**
