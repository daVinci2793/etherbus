# Phase 0 Research: Android Functional-Core Refactor & Security Hardening

## Decision 1: Pure Kotlin JVM Module (`android:core`)
- **Decision**: Use `org.jetbrains.kotlin.jvm` Gradle module (`android/core`) with `jvmToolchain(17)` and zero `android.*` dependencies.
- **Rationale**: Mirrors `EtherBus.Core` (`net10.0`) on Windows/Linux. Putting `android.jar` off `:core`'s classpath enforces Constitution Article I.1 at compile time, preventing accidental `Context`/`UsbManager`/`Log` coupling.
- **Alternatives Considered**: Keeping pure files inside `app/src/main/java` (rejected: no compile-time boundary preventing `android.*` imports).

## Decision 2: Explicit `CoreResult<T>` Discriminated Union
- **Decision**: Introduce `sealed interface CoreResult<out T>` (`Ok(value)` / `Fail(code, message)`) in `com.etherbus.core` matching `EtherBus.Core.Result<T>` on .NET 10.
- **Rationale**: Required by Constitution Article I.2 for expected domain validation/parse failures without throwing unchecked exceptions.

## Decision 3: Retiring Broken `ClientTab` & Tightening R8
- **Decision**: Remove `ClientTab` from `AppNavHost.kt` navigation (reducing TV left rail to the 3 working tabs: `Server`, `Gamepad`, `Settings`) and delete orphaned `IsochronousJitterBuffer` / `FfbJitterGuard`.
- **Rationale**: `UsbIpClient.kt:317` currently reads and discards URB bytes without forwarding to any local Android device, violating Constitution Article IV.3 ("no dead controls").
