# Task Breakdown 001: EtherBus Hard Fork

- [x] **T001**: Establish `.specify/memory/constitution.md` (5 engineering articles: Functional Core, Cross-Platform Least-Privilege Service, Fail-Closed Device Policies, Human-Centered UX/UI, Deterministic DevX).
- [x] **T002**: Lock `EtherBus` brand identity in `.specify/specs/001-hard-fork-architecture.md` and `README.md` with GPL v3 attribution.
- [x] **T003**: Detach `origin` remotes from `oscarlosu-lab/*` (`upstream` with `DISABLED` push URL).
- [x] **T004**: Complete symbol/namespace/service/pipe/socket rename in `EtherBus.Core`, `EtherBus.Service`, `EtherBus.slnx`, `USBAnywhere` UI, `USBAnywhere.Tests`, and `dev.ps1`.
- [x] **T005**: Rebrand Android TV user-facing strings (`strings.xml`, `AppNavHost.kt`) to `EtherBus`.
- [x] **T006**: Verify `dev.ps1 test-all` (250 Windows `.NET 10` tests + all Android tests), `dev.ps1 win-build` (0 warnings), `linux-x64` `systemd` publish, and `dev.ps1 android-build`.
- [ ] **T007**: Consolidate monorepo root (`windows/` + `android/` + GitHub Actions CI) and execute Phase 3 pure Thin UI cutover.
