# Implementation Plan: Automated Zero-Secret Release Code Signing

**Branch**: `003-release-code-signing` | **Date**: 2026-12-14 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `/specs/003-release-code-signing/spec.md`

## Summary

Eliminate Windows "Unknown publisher" UAC prompts and unblock WinGet submission (`EtherBus.EtherBus`) by integrating **SignPath Foundation** Free OSS Authenticode signing (`$0/mo`, HSM-backed, displays `SignPath Foundation` instead of maintainer personal identity) into `.github/workflows/release.yml` behind an explicit `ENABLE_WINDOWS_SIGNING` enablement switch (`FR-006`). Use a deterministic 4-stage signing pipeline (`pe-binaries` -> `msi` -> detached Burn `engine.exe` -> final `Setup.exe`) so MSI `ServiceHash` verification and Burn uninstall/repair UAC prompts stay 100% valid, add uniform `ProductName`/`ProductVersion` metadata to `EtherBus.CustomActions.csproj`, add pure functional verification helpers + post-signing CI checks, enforce Android certificate fingerprint continuity (`5C:6E:DA:76:...`), and publish the required SignPath Foundation `Code signing policy` in `README.md` and `docs/CODE-SIGNING.md`.

## Technical Context

**Language/Version**: C# / .NET 10 LTS (`EtherBus.Core`), PowerShell 5.1/7 (`Verify-ReleaseSignatures.ps1`, GitHub Actions `pwsh`), GitHub Actions YAML, WiX Toolset v5.0.2 (`wix burn detach`/`reattach`)

**Primary Dependencies**: `signpath/github-action-submit-signing-request@v3` (SHA-pinned), `WixToolset.Sdk` 5.0.2, `actions/attest@v4`, Android `apksigner`

**Storage**: N/A (CI/CD pipeline artifacts, GitHub Repository Variables/Secrets, static Markdown policy docs)

**Testing**: xUnit (`windows/tests/EtherBus.Tests` for pure `ReleaseSigningPolicy` checks), PowerShell negative/positive verification checks, hosted GitHub Actions CI + CodeQL, clean Windows 11 VM interactive UAC acceptance

**Target Platform**: GitHub-hosted `windows-latest` & `ubuntu-latest` CI runners; Windows 11 x64 end-user installs; Android TV / Shield APK continuity

**Project Type**: Cross-platform desktop/daemon/mobile release engineering & CI/CD pipeline

**Performance Goals**: Complete all signing stages inside a single release workflow run (`30 min` per-stage SignPath approval wait budget) with zero regressions to build times when `ENABLE_WINDOWS_SIGNING` is off

**Constraints**: Zero long-lived Windows private keys in GitHub Secrets; personal legal name must not appear on public certificates; only first-party EtherBus binaries may be signed (never upstream `HIDMaestro.Core.dll` or `usbip-win2`); fail closed on any signature/timestamp/fingerprint failure once enabled; MSI `eb_svc_sha256` must match signed `EtherBus.Service.exe`

**Scale/Scope**: 5 first-party inner Windows files (`EtherBus.Service.exe`, `EtherBus.UI.exe`, `EtherBus.CustomActions.CA.dll`, `Install-EtherBus.ps1`, `Uninstall-EtherBus.ps1`), 1 `.msi`, 1 detached Burn `engine.exe`, 1 `Setup.exe`, plus 1 Android `.apk` continuity check per release

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- **Article I (Functional Core, Imperative Shell)**: PASS. Signature/timestamp/publisher validation and Android `apksigner` fingerprint-continuity parsing live as pure `Result<T>` functions in `EtherBus.Core/ReleaseSigningPolicy.cs` with deterministic xUnit tests, separated from CI workflow and PowerShell I/O shells.
- **Article II (Least-Privilege Service Architecture, .NET 10 LTS)**: PASS. Preserves `.NET 10 LTS`, non-elevated `EtherBus.UI`, Session 0 `EtherBus.Service`, and exact post-signing `eb_svc_sha256` hash verification inside `InstallationActions.cs`.
- **Article III (Safe Defaults & Fail-Closed Policies)**: PASS. Signing fails closed whenever enabled (`ENABLE_WINDOWS_SIGNING == 'true'`) and leaves the release unpublished as a draft; Android signer continuity always fails closed on fingerprint mismatch; pull requests and non-tag builds have zero access to signing secrets.
- **Article IV (UX/UI & Zero Marketing Fluff)**: PASS. Eliminates "Unknown publisher" UAC friction honestly without claiming instant zero-warning SmartScreen before reputation stabilizes.
- **Article V (Deterministic DevX & Verification)**: PASS. All local build/test/style checks remain runnable via `dev.ps1`; live SignPath signing and WinGet submission are tracked explicitly as post-onboarding external acceptance gates.

*Post-Design Re-Check*: PASS (all 5 articles satisfied with zero violations).

## Project Structure

### Documentation (this feature)

```text
specs/003-release-code-signing/
├── spec.md                                 # Clarified specification (16/16 quality checks passing)
├── plan.md                                 # This file (/speckit-plan output)
├── research.md                             # Phase 0 SignPath, metadata, WiX Burn & continuity research
├── data-model.md                           # Phase 1 entities, invariants, and 4-stage state machine
├── quickstart.md                           # Phase 1 pre-flight, SignPath onboarding, and live acceptance guide
├── contracts/
│   └── signing-pipeline-contract.md        # Variables/secrets, SignPath XML configs, verification CLI contract
└── checklists/
    └── requirements.md                     # Spec quality checklist (16/16 passing)
```

### Source Code & Repository Touchpoints

```text
README.md                                                    # Add required SignPath "## Code signing policy" section
docs/CODE-SIGNING.md                                         # Full policy, user verification, revocation & rotation guide
docs/RELEASE.md                                              # Document SignPath 4-stage flow, ENABLE_WINDOWS_SIGNING, Android pin
packaging/windows/CustomActions/EtherBus.CustomActions.csproj # Uniform Product="EtherBus", Company, release Version metadata
windows/src/EtherBus.Core/ReleaseSigningPolicy.cs            # Pure Result<T> Authenticode & Android fingerprint validators
windows/tests/EtherBus.Tests/ReleaseSigningTests.cs          # Deterministic unit tests for signing & continuity rules
windows/scripts/Verify-ReleaseSignatures.ps1                 # Fail-closed PowerShell Authenticode + timestamp verifier
.github/workflows/release.yml                                # 4-stage SignPath signing (gated) + Android SHA-256 continuity gate
packaging/winget/README.md                                   # Update post-signing WinGet submission checklist
```

**Structure Decision**: Extend the existing repository layout cleanly (`EtherBus.Core` for pure policy/parsing, `windows/scripts` for standalone verification, `docs/` + `README.md` for public SignPath policy compliance, and `.github/workflows/release.yml` for release orchestration). No new projects or runtime dependencies are introduced.

## Complexity Tracking

No Constitution violations require justification.
