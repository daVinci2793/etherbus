# Feature Specification: Android Functional-Core Refactor & Security Hardening

**Feature Branch**: `004-android-functional-core-hardening`
**Created**: 2026-12-10
**Status**: In Progress (Phase 1 & Phase 2a Complete; Phase 2b & Phase 3 Ready)

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Eliminate Critical & High Security / Reliability Defects (Priority: P0)

A user runs EtherBus on an NVIDIA Shield TV / Android TV box on their home network. The Android app MUST NOT download updates from an untrusted upstream repository, MUST NOT bypass TLS certificate validation, MUST NOT allow two concurrent USB/IP import requests to corrupt a shared USB handle, and MUST NOT replay stale held gamepad inputs if a physical controller disconnects or freezes.

**Independent Test**: Run `:app:testDebugUnitTest` and verify `AndroidUpdateChecker` targets `daVinci2793/etherbus`, `AndroidManifest.xml` omits `REQUEST_INSTALL_PACKAGES`, `TlsSocketFactoryHelper.createTlsContext()` uses the platform trust store, `UsbHostManager.tryAcquireExclusiveDevice` rejects concurrent duplicate claims, and `UsbGamepadStreamManager` neutralizes stale held inputs and cleanly shuts down its watchdog in `stopServer()`.

### User Story 2 - Pure Kotlin JVM Functional Core (`android:core`) (Priority: P1)

A developer adds or modifies gamepad protocol codecs, XInput parsers, lease state transitions, or USB storage/category safety rules on Android without needing an Android emulator, mocked `Context`, or mocked `UsbManager`. All pure domain logic lives in a standalone Kotlin JVM Gradle module (`android:core`) with zero `android.*` dependencies and explicit `CoreResult<T>` discriminated return types (Constitution Article I.1, I.2).

**Independent Test**: Run `./gradlew :core:test` on any JVM host without an Android SDK emulator and confirm all pure codec, parser, lease reducer, serial matcher, and storage-safety policy unit tests pass in under 5 seconds.

### User Story 3 - Prune Dead Upstream Surface & Modernize Imperative Shell (Priority: P2)

A user opens EtherBus on their TV and sees only working, purposeful tabs (`Server`, `Gamepad`, `Settings`) with zero broken legacy tabs (`ClientTab` dummy byte-discarding loop), zero dead upstream bloat (`IsochronousJitterBuffer`, `FfbJitterGuard`), lifecycle-bound `SupervisorJob` coroutine scopes, explicit constructor-injected dependencies (`AppContainer`), and tighter R8 shrinking rules.

**Independent Test**: Build Release APK (`.\dev.ps1 android-publish`), verify `ClientTab` is retired from navigation, confirm zero unstructured `CoroutineScope(Dispatchers.IO)` leaks remain in active code, confirm APK size shrinks or holds steady, and verify live Shield TV UI via ADB/`scrcpy`.

## Edge Cases

- **Stalled wireless dongle**: A wireless 2.4G dongle remains USB-enumerated after its physical controller loses battery; after 2s of non-positive USB reads while inputs were held, Android MUST neutralize the virtual slot rather than replaying held inputs indefinitely.
- **Two identical controllers without serials**: Two identical `VID:PID` controllers connected simultaneously without unique serial numbers MUST be flagged ambiguous by `GamepadLeaseReducer.matchBoundDevices` rather than silently misassigning Player 1 and Player 2.
- **Service restart during active PC lease**: If `UsbIpServerService` is stopped and restarted while the PC is still renewing leases every 10s, the fresh `UsbGamepadStreamManager` instance MUST recover cleanly without stranding streams.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST target `daVinci2793/etherbus` in `AndroidUpdateChecker` and MUST NOT request `REQUEST_INSTALL_PACKAGES` in `AndroidManifest.xml`.
- **FR-002**: System MUST fail closed on TLS certificate validation (`OWASP MASVS-NETWORK-1`, `RFC 8446`) and MUST NOT contain a permissive no-op `X509TrustManager`.
- **FR-003**: System MUST acquire USB device handles atomically (`tryAcquireExclusiveDevice`) so concurrent `OP_REQ_IMPORT` workers cannot share or close the same `UsbDeviceConnection`.
- **FR-004**: System MUST register gamepad stream jobs lazily (`CoroutineStart.LAZY`) before starting, neutralize stale held inputs when a USB device detaches or stalls, and call `shutdown()` + reset `leaseState` on `UsbIpServerService.stopServer()`.
- **FR-005**: System MUST isolate pure domain logic (`CoreResult<T>`, `GamepadUdpCodec`, `XInputReportParser`, `GamepadLeaseReducer`, `UsbCategoryPolicy`) inside a pure Kotlin JVM module (`android:core`) with zero `android.*` imports (Constitution Article I.1, I.2).
- **FR-006**: Pure domain operations in `android:core` MUST return explicit discriminated `CoreResult<T>` values for expected validation/parse failures rather than throwing unchecked exceptions.
- **FR-007**: System MUST retire the broken `ClientTab` (dummy byte-discarding loop) from `AppNavHost.kt` and delete dead orphaned upstream files (`IsochronousJitterBuffer.kt`, `FfbJitterGuard.kt`, `DualSenseAndSimRacingTest.kt`).
- **FR-008**: All active Android coroutine scopes MUST use `SupervisorJob` (or `lifecycleScope` / `viewModelScope`) and cancel deterministically on lifecycle teardown.
- **FR-009**: Global mutable runtime state in active server/UI paths MUST be consolidated behind an explicit `AppContainer` (or explicitly documented as a scoped Phase 4 follow-up where legacy settings/catalog remain).
- **FR-010**: Release APK MUST tighten `proguard-rules.pro` (removing wholesale `-keep class com.usbanywhere.gaming.**` / `audio.**` wildcards where unused) and pass full `:core:test`, `:app:testDebugUnitTest`, and live Shield verification (Constitution Article V.2).

### Success Criteria *(mandatory)*

- **SC-001**: `./gradlew :core:test` executes pure JVM unit tests with zero Android runtime dependencies and 100% pass rate in under 5 seconds.
- **SC-002**: Zero `permissiveTrustManager` references, zero `oscarlosu-lab` update endpoints, and zero `REQUEST_INSTALL_PACKAGES` permissions remain in `android/`.
- **SC-003**: `./gradlew :core:test :app:testDebugUnitTest :app:assembleRelease` passes with 0 errors.
- **SC-004**: Live NVIDIA Shield verification confirms `Server`, `Gamepad`, and `Settings` tabs render cleanly with D-pad focus and active PC lease sync.

## Normative & Informative References

- **Android Guide to App Architecture (MAD)**: <https://developer.android.com/topic/architecture>
- **Kotlin Structured Concurrency**: <https://kotlinlang.org/docs/coroutines-basics.html#structured-concurrency>
- **OWASP MASVS (`MASVS-NETWORK-1`, `MASVS-PLATFORM-1`)**: <https://mas.owasp.org/MASVS/>
- **Azure Well-Architected Framework (Security & Reliability)**: <https://learn.microsoft.com/en-us/azure/well-architected/>
- **RFC 8446 (TLS 1.3)** & **RFC 2104 (HMAC)**
