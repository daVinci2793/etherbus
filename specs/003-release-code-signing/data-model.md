# Data Model: Automated Zero-Secret Release Code Signing (`003-release-code-signing`)

**Date**: 2026-12-14
**Feature**: [spec.md](spec.md)

## Entities

### 1. `SigningPipelineMode` (Enumeration)
- `UnsignedPreOnboarding`: `vars.ENABLE_WINDOWS_SIGNING != 'true'`; Windows builds skip SignPath submission and publish unsigned artifacts with `SHA256SUMS.txt` and SLSA Build L2 provenance.
- `SignPathEnforced`: `vars.ENABLE_WINDOWS_SIGNING == 'true'`; all four Windows signing stages and post-signing Authenticode/timestamp checks are mandatory and fail closed.

### 2. `SigningStageSpec` (Immutable Record)
Represents one atomic signing request submitted to SignPath Foundation during `build-windows`.

| Field | Type | Constraints / Validation |
| --- | --- | --- |
| `StageId` | `string` | One of `pe-binaries`, `msi-package`, `burn-engine`, `burn-bundle` |
| `ArtifactConfigurationSlug` | `string` | Matches configured SignPath XML artifact configuration (`etherbus-pe-zip`, `etherbus-msi`, `etherbus-burn-pe`) |
| `TargetFiles` | `IReadOnlyList<string>` | Strict allowlist of EtherBus-authored files only (never upstream `HIDMaestro.Core.dll` or `usbip-win2` files) |
| `ExpectedProductName` | `string` | Must equal `"EtherBus"` on all PE targets |
| `ExpectedProductVersion` | `string` | Must equal release SemVer (`X.Y.Z`) |

### 3. `AuthenticodeCheckInput` & `AuthenticodeCheckResult`
Pure functional verification inputs and outcomes for post-signing CI validation.

| Field | Type | Constraints / Validation |
| --- | --- | --- |
| `FilePath` | `string` | Non-empty file name or path |
| `SignatureStatus` | `string` | Must equal `"Valid"` (case-insensitive) |
| `SignerSubject` | `string?` | Must contain expected publisher (`CN=SignPath Foundation`) |
| `HasTimestamp` | `bool` | Must be `true` (RFC 3161 trusted timestamp present) |
| `Outcome` | `Result<bool>` | `Ok(true)` only when all three checks pass; otherwise explicit error code (`SIGNATURE_INVALID`, `UNTRUSTED_PUBLISHER`, `TIMESTAMP_MISSING`) |

### 4. `AndroidSignerCheck`
Pure functional verification of `apksigner verify --print-certs` output against the pinned EtherBus release certificate.

| Field | Type | Constraints / Validation |
| --- | --- | --- |
| `ExpectedSha256Hex` | `string` | 64-char hex (`5c6eda765be8f1e9bb65cf19a52e81c64c3bf0b8365b716d62d4258757e788b4`) |
| `ObservedOutput` | `string` | Raw stdout from `apksigner verify --print-certs` |
| `Outcome` | `Result<string>` | `Ok(observedHex)` on exact match; `Fail("ANDROID_SIGNER_MISMATCH", ...)` or `Fail("ANDROID_SIGNER_MISSING", ...)` otherwise |

### 5. `PublishedVerificationBundle`
Logical release-time aggregate enforced by `publish-release`.

| Field | Type | Invariants |
| --- | --- | --- |
| `Tag` | `string` | Matches `^v\d+\.\d+\.\d+$` and equals workflow commit SHA |
| `WindowsArtifacts` | 3 files | `EtherBus-vX.Y.Z-win-x64-Setup.exe`, `EtherBus-vX.Y.Z-win-x64.msi`, `EtherBus-vX.Y.Z-win-x64-portable.zip` (all signed when `SignPathEnforced`) |
| `LinuxArtifacts` | 2 files | `etherbus-service_X.Y.Z-1_amd64.deb`, `etherbus-service_X.Y.Z-1_arm64.deb` |
| `AndroidArtifact` | 1 file | `EtherBus-vX.Y.Z-android-release.apk` (pinned signer fingerprint verified) |
| `ChecksumsFile` | `SHA256SUMS.txt` | Computed strictly over final published artifacts AFTER all signing completes |
| `Attestation` | SLSA Build L2 | Generated over `SHA256SUMS.txt` via `actions/attest@v4` before `--draft=false` |

## State Transitions (Windows Release Signing)

```text
[Unsigned Binaries Built]
   |
   |-- ENABLE_WINDOWS_SIGNING != 'true' --> [Build ZIP + MSI + Burn] --> [Upload Unsigned]
   |
   |-- ENABLE_WINDOWS_SIGNING == 'true' -->
         [Stage 1: Sign Service.exe, UI.exe, CustomActions.CA.dll, *.ps1]
            --> Verify Authenticode + Timestamp (fail closed)
         --> [Package portable.zip & Build MSI (hashes signed Service.exe)]
         --> [Stage 2: Sign EtherBus.msi]
            --> Verify Authenticode + Timestamp (fail closed)
         --> [Build Burn Setup.exe (embeds signed MSI) & wix burn detach engine.exe]
         --> [Stage 3: Sign engine.exe]
            --> Verify Authenticode + Timestamp (fail closed)
         --> [wix burn reattach engine.exe]
         --> [Stage 4: Sign EtherBus-Setup.exe]
            --> Verify Authenticode + Timestamp (fail closed)
         --> [Upload Final Signed Artifacts -> publish-release -> SHA256SUMS + SLSA + --draft=false]
```
