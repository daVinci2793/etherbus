# Contributing to EtherBus

Thank you for contributing to **EtherBus**! Before opening a pull request, please review the project's engineering invariants in [`.specify/memory/constitution.md`](.specify/memory/constitution.md).

## Engineering Standards
- **Functional Core First**: Keep domain logic pure, immutable, and side-effect-free inside `EtherBus.Core` (`.NET 10`) or pure Kotlin predicates on Android. Use `Result<T>` rather than exception-driven control flow.
- **Zero Warnings**: `EtherBus.Core`, `EtherBus.Service`, and `EtherBus.UI` compile with `TreatWarningsAsErrors=true`.
- **Least Privilege**: Desktop UI code MUST run non-elevated (`asInvoker`) and talk exclusively over local IPC (`\\.\pipe\EtherBus.Control.v1` or `/run/etherbus/control.sock`).
- **Focused Tests**: Add unit tests for every new state transition, parser, or security policy.

## Local Verification
Run the deterministic DevX script from the repository root:

```powershell
.\dev.ps1 doctor         # Verify .NET 10, JDK 21, Android SDK
.\dev.ps1 test-all       # Run Windows (.NET 10 xUnit) + Android JVM tests
.\dev.ps1 win-build      # Build windows/EtherBus.slnx in Release
.\dev.ps1 android-build  # Build Android Debug APK
```

## License
All contributions are licensed under **GNU GPL v3.0**.
