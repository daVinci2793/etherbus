# Contributing to EtherBus

## Engineering Standards

- Put decision logic in `EtherBus.Core` (`.NET 10`) or `android:core` (Kotlin). Pass immutable values and return `Result<T>` or `CoreResult<T>` for expected failures. Keep device and network I/O in the service or app layer.
- `EtherBus.Core`, `EtherBus.Service`, and `EtherBus.UI` compile with `TreatWarningsAsErrors=true`, so any warning fails the build.
- Desktop UI code must run non-elevated (`asInvoker`) and communicate only over local IPC (`\\.\pipe\EtherBus.Control.v1` or `/run/etherbus/control.sock`).
- Keep safe defaults: never export Mass Storage (`0x08`) without explicit opt-in, and fail closed on ambiguous USB reconnects.
- Add unit tests for every new state transition, parser, or security policy.
- Use [Conventional Commits](https://www.conventionalcommits.org/) (`fix:`, `feat:`, `docs:`, `ci:`, `refactor:`) so release automation versions changes accurately.

## Local Verification

On Windows, run `dev.ps1` from the repository root:

```powershell
.\dev.ps1 doctor         # Verify .NET 10, JDK 21, Android SDK
.\dev.ps1 test-all       # Run Windows (.NET 10 xUnit) + Android JVM tests
.\dev.ps1 style-check    # Run dotnet format, Spotless, and Android lint
.\dev.ps1 win-build      # Build windows/EtherBus.slnx in Release
.\dev.ps1 android-build  # Build Android Debug APK
```

On Linux, run the cross-platform checks directly:

```bash
dotnet test windows/tests/EtherBus.Tests/EtherBus.Tests.csproj --filter "Platform!=Windows"
docker build --target tests -f docker/Dockerfile.service .
docker build --target package-checks -f docker/Dockerfile.service .
(cd android && ./gradlew spotlessCheck :core:test :app:testDebugUnitTest :app:lintDebug --no-daemon)
```

## License

All contributions are licensed under **GNU GPL v3.0**.
