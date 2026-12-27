---
description: "Actionable, dependency-ordered task list for 003-release-code-signing"
---

# Tasks: Automated Zero-Secret Release Code Signing

**Input**: Design documents from `specs/003-release-code-signing/`

**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/signing-pipeline-contract.md`, `quickstart.md`

## Format: `[ID] [P?] [Story?] Description`

- **[P]**: Can run in parallel (different files, no dependencies on incomplete tasks)
- **[Story]**: User story label (`[US1]`, `[US2]`, `[US3]`) required for user story phases only

---

## Phase 1: Setup (Policy & Metadata Prerequisites)

**Purpose**: Satisfy SignPath Foundation public policy and PE file-metadata prerequisites without breaking existing unsigned builds

- [ ] T001 [P] Add the required `## Code signing policy` section (SignPath attribution, `@daVinci2793` author/reviewer/approver roles, privacy statement, and link to `docs/CODE-SIGNING.md`) in `README.md` per `contracts/signing-pipeline-contract.md`
- [ ] T002 [P] Create `docs/CODE-SIGNING.md` documenting SignPath Foundation trust domains, upstream dependency boundaries, user verification commands, key-revocation/rotation procedures, and the Android offline keystore backup policy
- [ ] T003 Align PE metadata in `packaging/windows/CustomActions/EtherBus.CustomActions.csproj` by importing `windows/Directory.Build.props` (or setting uniform `<Product>EtherBus</Product>`, `<Company>EtherBus</Company>`, and release `<Version>`) to satisfy `data-model.md` `SigningStageSpec.ExpectedProductName` and `SigningStageSpec.ExpectedProductVersion`

---

## Phase 2: Foundational (Pure Functional Validation Core & Tests)

**Purpose**: Pure functional verification rules in `EtherBus.Core` and unit tests that all user stories rely on

- [ ] T004 Implement `ReleaseSigningPolicy` pure functional validators (`SigningPipelineMode`, `AuthenticodeCheckInput`, `ValidateAuthenticode`, and `ValidateAndroidSignerFingerprint`) in `windows/src/EtherBus.Core/ReleaseSigningPolicy.cs`, enforcing `data-model.md` `SigningPipelineMode`, `AuthenticodeCheckInput.FilePath`, `AuthenticodeCheckInput.SignatureStatus`, `AuthenticodeCheckInput.SignerSubject`, `AuthenticodeCheckInput.HasTimestamp`, `AuthenticodeCheckResult.Outcome`, `AndroidSignerCheck.ExpectedSha256Hex`, `AndroidSignerCheck.ObservedOutput`, and `AndroidSignerCheck.Outcome`
- [ ] T005 Add deterministic xUnit tests covering valid/invalid Authenticode status, untrusted publisher rejection, missing timestamp rejection, valid/mismatched/missing Android SHA-256 signer digests, and signing allowlist rules in `windows/tests/EtherBus.Tests/ReleaseSigningTests.cs`

**Checkpoint**: `.\dev.ps1 win-test` passes with pure functional signing and continuity policy invariants verified.

---

## Phase 3: User Story 1 - Trusted Windows Installation Without Unknown Publisher Warnings (Priority: P1) (MVP)

**Goal**: Provide fail-closed post-signing Windows Authenticode + RFC 3161 timestamp verification and verify uniform metadata across all first-party Windows binaries, MSI, and Burn bootstrapper.

**Independent Test**: Run `Verify-ReleaseSignatures.ps1` against an unsigned local MSI/Setup EXE and confirm non-zero fail-closed exit; inspect `ProductName` and `ProductVersion` on `EtherBus.Service.exe`, `EtherBus.UI.exe`, and `EtherBus.CustomActions.CA.dll` to confirm exact match.

- [ ] T006 [P] [US1] Create fail-closed `windows/scripts/Verify-ReleaseSignatures.ps1` enforcing `Get-AuthenticodeSignature` `Status == 'Valid'`, `SignerCertificate.Subject` match, and non-null `TimeStamperCertificate` per `contracts/signing-pipeline-contract.md` and `data-model.md` `AuthenticodeCheckInput.FilePath`, `AuthenticodeCheckInput.SignatureStatus`, `AuthenticodeCheckInput.SignerSubject`, and `AuthenticodeCheckInput.HasTimestamp`
- [ ] T007 [US1] Update `.github/workflows/release.yml` (`build-windows`) to pass `-p:Version=$ver` when building `packaging/windows/CustomActions/EtherBus.CustomActions.csproj` and assert uniform `ProductName == "EtherBus"` across `EtherBus.Service.exe`, `EtherBus.UI.exe`, and `EtherBus.CustomActions.CA.dll` before packaging (`data-model.md` `SigningStageSpec.ExpectedProductName`, `SigningStageSpec.ExpectedProductVersion`)

**Checkpoint**: Local Windows binaries carry SignPath-compliant metadata and `Verify-ReleaseSignatures.ps1` enforces fail-closed Authenticode verification.

---

## Phase 4: User Story 2 - Zero-Secret, Human-Approved Release Signing Pipeline (Priority: P1)

**Goal**: Wire the explicit `ENABLE_WINDOWS_SIGNING` enablement switch and 4-stage SignPath Foundation signing sequence (`pe-binaries` -> `msi-package` -> detached Burn `engine.exe` -> final `Setup.exe`) into `.github/workflows/release.yml` so checksums and SLSA Build L2 provenance strictly cover final signed artifacts.

**Independent Test**: Verify `.github/workflows/release.yml` syntax and logic with `ENABLE_WINDOWS_SIGNING` unset (clean unsigned release build) and inspect the gated 4-stage SignPath flow, strict first-party allowlist, `wix burn detach`/`reattach`, and post-signing `Verify-ReleaseSignatures.ps1` calls.

- [ ] T008 [US2] Wire the gated 4-stage SignPath Foundation signing workflow (`vars.ENABLE_WINDOWS_SIGNING == 'true'`) into `build-windows` in `.github/workflows/release.yml` using SHA-pinned `signpath/github-action-submit-signing-request@v3`, standardized `<zip-file>` root uploads, pinned WiX v5.0.2 CLI (`dotnet tool install --global wix --version 5.0.2`) for `wix burn detach`/`reattach` of `engine.exe`, enforcing `data-model.md` `SigningPipelineMode`, `SigningStageSpec.StageId`, `SigningStageSpec.ArtifactConfigurationSlug`, and `SigningStageSpec.TargetFiles` (strictly first-party EtherBus files only), and `Verify-ReleaseSignatures.ps1` after every stage
- [ ] T009 [US2] Verify `publish-release` in `.github/workflows/release.yml` computes `SHA256SUMS.txt` and `actions/attest@v4` strictly over the final uploaded signed artifacts (`data-model.md` `PublishedVerificationBundle.Tag`, `PublishedVerificationBundle.WindowsArtifacts`, `PublishedVerificationBundle.LinuxArtifacts`, `PublishedVerificationBundle.AndroidArtifact`, `PublishedVerificationBundle.ChecksumsFile`, `PublishedVerificationBundle.Attestation`) and fails closed on missing or invalid signatures when signing is enabled

**Checkpoint**: `.github/workflows/release.yml` supports both pre-onboarding unsigned releases and fail-closed 4-stage SignPath releases with zero private Windows keys in repository secrets.

---

## Phase 5: User Story 3 - Android Release Signing Continuity & Key Safety (Priority: P2)

**Goal**: Guarantee that every published Android release APK is signed with the exact pinned `etherbus` release certificate so existing NVIDIA Shield and Obtainium installations upgrade in place without losing paired credentials.

**Independent Test**: Run the `apksigner verify --print-certs` SHA-256 continuity check locally against a signed release APK and verify it passes on `5c6eda76...` and fails closed on any mismatched digest.

- [ ] T010 [US3] Add the mandatory fail-closed Android signing certificate SHA-256 continuity check (`5c6eda765be8f1e9bb65cf19a52e81c64c3bf0b8365b716d62d4258757e788b4`) immediately after `apksigner verify --print-certs` in `build-android` in `.github/workflows/release.yml` (`data-model.md` `AndroidSignerCheck.ExpectedSha256Hex`, `AndroidSignerCheck.ObservedOutput`, `AndroidSignerCheck.Outcome`)

**Checkpoint**: Any accidental Android keystore mismatch aborts `build-android` before release publication.

---

## Phase 6: Polish, Docs & Verification

**Purpose**: Reconcile documentation, verify local build/test/format gates, and track external onboarding/acceptance gates explicitly

- [ ] T011 [P] Update `docs/RELEASE.md` and `packaging/winget/README.md` with the 4-stage SignPath signing workflow, `ENABLE_WINDOWS_SIGNING` switch, Android SHA-256 continuity pin, and post-signing WinGet submission steps
- [ ] T012 Run local validation (`.\dev.ps1 win-build`, `.\dev.ps1 test-all`, `.\dev.ps1 style-check`, `.\dev.ps1 win-bundle`, metadata check, and negative `Verify-ReleaseSignatures.ps1` check) per `specs/003-release-code-signing/quickstart.md`
- [ ] T013 Run an adversarial independent review of the complete Spec 003 diff (workflow security boundaries, SignPath artifact allowlist, `ServiceHash` ordering, Burn detach/reattach, and `Verify-ReleaseSignatures.ps1`)
- [ ] T014 [External] Submit the SignPath Foundation Free OSS onboarding application at `https://signpath.org/`, install the SignPath GitHub App, register the 3 artifact configurations (`etherbus-pe-zip`, `etherbus-msi`, `etherbus-burn-pe`), and configure repo variables (`SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_SIGNING_POLICY_SLUG`, `ENABLE_WINDOWS_SIGNING=true`) + `SIGNPATH_API_TOKEN`
- [ ] T015 [External] Cut the first SignPath-signed release and verify on a clean Windows 11 VM (`Setup.exe` install UAC and Add/Remove Programs uninstall UAC both show `SignPath Foundation`, `Verify-ReleaseSignatures.ps1` exits `0`, `gh attestation verify` passes, and Shield APK upgrades in place preserving pairing)
- [ ] T016 [External] Generate, validate (`winget validate`), and submit the signed `EtherBus.EtherBus` manifest to `microsoft/winget-pkgs` per `packaging/winget/README.md`

---

## Dependencies & Execution Order

- **Phase 1 (T001-T003)** -> T001, T002, T003 can run in parallel.
- **Phase 2 (T004-T005)** -> Independent of T001/T002; blocks Story checkpoints.
- **Phase 3 (US1: T006-T007)** -> Depends on T003 and Phase 2.
- **Phase 4 (US2: T008-T009)** -> Depends on T006 and T007.
- **Phase 5 (US3: T010)** -> Independent of US1/US2 (`build-android` in `release.yml`).
- **Phase 6 (T011-T013)** -> Local verification & review; blocks PR merge. **T014-T016** are explicit external onboarding & live acceptance gates after PR merge.

## Implementation Strategy

### Repository MVP (T001-T013)
Completes 100% of repository-side deliverables so `main` satisfies every SignPath Foundation onboarding requirement (`README.md` policy, `docs/CODE-SIGNING.md`, uniform PE metadata, pure `ReleaseSigningPolicy` + unit tests, `Verify-ReleaseSignatures.ps1`, gated 4-stage `release.yml` wiring, and Android SHA-256 continuity gate) without blocking `v2.2.0` releases.

### External Activation (T014-T016)
Maintainer submits the SignPath Foundation OSS application, activates `ENABLE_WINDOWS_SIGNING=true` once approved, validates the first signed release on a clean Windows 11 VM + Shield, and submits the signed MSI to WinGet.
