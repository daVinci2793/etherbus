# Phase 0 Research: Android Functional-Core Refactor & Security Hardening

## Decision 1: Pure Kotlin JVM Module (`android:core`)

- **Decision**: Use `org.jetbrains.kotlin.jvm` Gradle module (`android/core`) with a JDK 21 toolchain, JVM 17 output and zero `android.*` dependencies.
- **Rationale**: Mirrors `EtherBus.Core` (`net10.0`) on Windows/Linux. Putting `android.jar` off `:core`'s classpath enforces Constitution Article I.1 at compile time, so pure code cannot couple to `Context`/`UsbManager`/`Log` by accident.
- **Alternatives Considered**: Keeping pure files inside `app/src/main/java` (rejected: no compile-time boundary preventing `android.*` imports).

## Decision 2: Explicit `CoreResult<T>` Discriminated Union

- **Decision**: Introduce `sealed interface CoreResult<out T>` (`Ok(value)` / `Fail(code, message)`) in `com.etherbus.core` matching `EtherBus.Core.Result<T>` on .NET 10.
- **Rationale**: Required by Constitution Article I.2 for expected domain validation/parse failures without throwing unchecked exceptions.

## Decision 3: Retiring Broken `ClientTab` & Tightening R8

- **Decision**: Remove `ClientTab` from `AppNavHost.kt` navigation (reducing TV left rail to the 3 working tabs: `Server`, `Gamepad`, `Settings`) and delete orphaned `IsochronousJitterBuffer` / `FfbJitterGuard`.
- **Rationale**: The former importer read and discarded URB bytes without forwarding them to a local device. Its unused client/discovery and simulated-input dependencies are removed alongside the inactive controls.
