# Implementation Plan: Automated Zero-Secret Release Code Signing

**Branch**: `003-release-code-signing` | **Date**: 2026-12-14 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `/specs/003-release-code-signing/spec.md`

## Summary

After SignPath Foundation approves the project, enable Windows Authenticode signing in `.github/workflows/release.yml` with `ENABLE_WINDOWS_SIGNING` (`FR-006`). The proposed Free OSS service (`$0/mo`) keeps the signing key in an HSM and displays `SignPath Foundation` as the publisher on UAC prompts. Signing is a prerequisite for submitting `EtherBus.EtherBus` to WinGet.

Sign in four stages: `pe-binaries`, the `msi`, the detached Burn `engine.exe`, then the final `Setup.exe`. This order lets the MSI record the signed service's `ServiceHash` and preserves the engine signature for repair and uninstall. Give `EtherBus.CustomActions.csproj` the same `ProductName` and `ProductVersion` as the other binaries, and call pure verification helpers from CI after signing.

Check the Android signing certificate fingerprint (`5C:6E:DA:76:...`) before publishing an APK. Publish the required SignPath Foundation `Code signing policy` in `README.md` and `docs/CODE-SIGNING.md`.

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
- **Article IV (UX/UI)**: PASS. Authenticode identifies the publisher in UAC. SmartScreen can still warn about a signed release while it builds reputation.
- **Article V (Deterministic DevX & Verification)**: PASS. All local build/test/style checks remain runnable via `dev.ps1`; live SignPath signing and WinGet submission are tracked explicitly as post-onboarding external acceptance gates.

*Post-Design Re-Check*: PASS (all 5 articles satisfied with zero violations).

## Project Structure

### Documentation (this feature)

```text
specs/003-release-code-signing/
├── spec.md                                 # Requirements and signing decisions
├── plan.md                                 # Signing stages and dependencies
├── research.md                             # Phase 0 SignPath, metadata, WiX Burn & continuity research
├── data-model.md                           # Phase 1 entities, invariants, and 4-stage state machine
├── quickstart.md                           # Phase 1 pre-flight, SignPath onboarding, and live acceptance guide
├── contracts/
│   └── signing-pipeline-contract.md        # Variables/secrets, SignPath XML configs, verification CLI contract
└── checklists/
    └── requirements.md                     # Spec quality checklist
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
