# Quickstart Validation Guide: 004-android-functional-core-hardening

## 1. Pure JVM Core & App Unit Tests (SC-001, SC-003)

```powershell
.\dev.ps1 android-test
```

Expected: Both `:core:test` and `:app:testDebugUnitTest` pass with 0 failures.

## 2. Release APK Verification (SC-002, SC-003)

```powershell
.\dev.ps1 android-publish
```

Expected: the local development APK builds with R8 minification. Update installation
requires an explicit user action, the system install permission and an installer
handoff. Release publication uses the CI signing process; a local build is for
acceptance only.

Build the instrumentation APK with `:app:assembleDebugAndroidTest`. On authorized
API 26 and current-API targets, run `ControlTlsIdentityTest` and
`AppNavigationTest` using `AndroidJUnitRunner`. Record device/API, results and
any failures in the audit acceptance evidence.

## 3. Live NVIDIA Shield TV Verification (SC-004, Constitution Art. V.2)

1. Deploy the acceptance APK to an explicitly authorized test device.
2. Confirm Left `NavigationRail` shows clean 3-tab layout (`Server`, `Gamepad`, `Settings`) with D-pad focus rings.
3. Pair the PC after matching the full Android fingerprint, then configure slots.
   Confirm successful lease renewal on `Gamepad` and locally retained Adopted Storage.
4. Recreate the activity and check the selected tab. Verify D-pad entry, navigation,
   Back-to-rail behavior, dialog contrast and revocation.
