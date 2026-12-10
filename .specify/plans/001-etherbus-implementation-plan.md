# Implementation Plan 001: EtherBus Monorepo & Thin UI Cutover

## Phase 1: SpecKit & Origin Separation (Completed)
- Lock `EtherBus` in `.specify/memory/constitution.md` and `.specify/specs/001-hard-fork-architecture.md`.
- Detach `origin` remotes from `oscarlosu-lab/*` (rename to `upstream` with push URL `DISABLED`).
- Preserve GNU GPL v3.0 license and upstream attribution in `README.md` and `LICENSE`.

## Phase 2: Core, Service & Solution Rebrand (`.NET 10 LTS`)
- Rename `USBAnywhere.Core` -> `EtherBus.Core` (`net10.0`, `TreatWarningsAsErrors=true`, `PipeName = "EtherBus.Control.v1"`).
- Rename `USBAnywhere.Service` -> `EtherBus.Service` (`net10.0`, `win-x64;win-arm64;linux-x64;linux-arm64`, `EtherBusService` on Windows, `AddSystemd()` + `/run/etherbus/control.sock` on Linux, `--ephemeral --parent-pid` sidecar mode).
- Rename `USBAnywhere.slnx` -> `EtherBus.slnx` and update `Directory.Build.props` + `dev.ps1`.
- Rebrand Windows Fluent UI window title & Android TV `app_name` / TopAppBar to `EtherBus`.

## Phase 3: Monorepo Consolidation & Pure Thin UI Cutover (Next)
- Consolidate `windows/` and `android/` under a single `EtherBus` git root with clean history and CI workflows (`.github/workflows/ci.yml` building Windows `.NET 10`, Linux `systemd` ELF, and Android Debug APK).
- Move persistent `%ProgramData%\EtherBus\config.json`, `ConnectionMonitor`, Sunshine session polling, and live `usbip port` parsing into `EtherBus.Service`.
- Replace legacy `MainWindow.xaml.cs` (~1,800 lines) with pure reactive `EtherBus.UI` talking exclusively over `\\.\pipe\EtherBus.Control.v1` (with `--ephemeral` sidecar fallback for portable users).
- Rename Android `applicationId` + Kotlin package + JNI C++ symbol prefixes (`Java_com_etherbus_...`) atomically.
