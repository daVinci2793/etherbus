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
Expected: `dist\EtherBus-android-release.apk` builds cleanly with R8 minification, zero `REQUEST_INSTALL_PACKAGES` permission, and zero `permissiveTrustManager` references.

## 3. Live NVIDIA Shield TV Verification (SC-004, Constitution Art. V.2)
1. Deploy updated `dist\EtherBus-android-release.apk` to Shield (`10.10.30.175`).
2. Confirm Left `NavigationRail` shows clean 3-tab layout (`Server`, `Gamepad`, `Settings`) with D-pad focus rings.
3. Confirm PC lease auto-syncs within 10s on `Gamepad` tab and Adopted Storage drives remain unshared on `Server` tab.
