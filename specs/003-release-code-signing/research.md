# Phase 0 Research: Automated Zero-Secret Release Code Signing (`003-release-code-signing`)

**Date**: 2026-12-14 **Status**: Complete (All technical unknowns resolved from primary sources)

## 1. Windows Signing Provider & SignPath Foundation Terms

- **Decision**: Use **SignPath Foundation** (`signpath.org`, Free OSS subscription) via the official `signpath/github-action-submit-signing-request@v3` GitHub Action (pinned to commit SHA) with `ENABLE_WINDOWS_SIGNING` repository variable gating.
- **Rationale**:
  - Costs `$0/yr`, stores the private signing key in SignPath's HSM (zero long-lived Windows private keys in GitHub Secrets), displays `SignPath Foundation` on Windows UAC prompts (keeping maintainer personal legal identity off public certificates), and carries established global SmartScreen reputation.
  - SignPath's GitHub Trusted Build System connector independently verifies artifact origin via GitHub's API (confirming artifacts were built on GitHub-hosted runners from `daVinci2793/etherbus`), and every signing request requires manual human approval in the SignPath UI.
- **Alternatives considered**:
  - *Microsoft Azure Artifact Signing (Individual, ~$9.99/mo)*: Rejected for Spec 003 because individual certificates publicly expose the maintainer's legal name and city/state on every UAC prompt and file Properties dialog, and require a paid Azure subscription plus initial SmartScreen reputation ramp-up.
  - *BYOCA (Azure Key Vault + offline Smallstep CA)*: Obsolete now that EtherBus is public; self-signed roots show "Unknown publisher" on every public Windows machine.
  - *Traditional Commercial/OSS CA (e.g., Certum OSS)*: Paid annual cost with heavier CI integration than SignPath's native GitHub connector.
- **Reputation & Acceptance Gate (`https://signpath.org/terms`)**:
  - SignPath Foundation explicitly distinguishes developer libraries from executable desktop installers: for executable programs, SignPath requires verifiable public reputation (download statistics, GitHub insights, community discussions, or media/blog references) and reserves sole discretion over acceptance.
  - EtherBus meets every technical, licensing (GNU GPL v3.0, zero proprietary payloads), privacy, uninstallation, and verifiable-build requirement in the Code of Conduct; implementation is paused solely to let public project reputation accumulate organically before applying.

## 2. Mandatory SignPath Foundation Policy & Metadata Prerequisites

From primary source `https://signpath.org/terms.html`:

- **Decision**: Satisfy every SignPath Foundation prerequisite in the repository before submitting the onboarding application.
- **Exact requirements verified**:
  1. **Public Code Signing Policy**: Must use the exact heading **`Code signing policy`** on `README.md` (project home page) and link/reference it from release docs (`docs/RELEASE.md`), containing:
     - Exact attribution: `"Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)"`.
     - Explicit team roles: **Authors / Committers and Reviewers** (`@daVinci2793`) and **Approvers** (`@daVinci2793`).
     - Privacy statement: `"This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it."` (plus clear reference to user-configured LAN/WireGuard USB/IP and gamepad peers).
  2. **First-party binaries only**: Sign ONLY EtherBus-authored binaries (`EtherBus.Service.exe`, `EtherBus.UI.exe`, `EtherBus.CustomActions.CA.dll`, `Install-EtherBus.ps1`, `Uninstall-EtherBus.ps1`, `EtherBus-vX.Y.Z-win-x64.msi`, Burn `engine.exe`, and `EtherBus-vX.Y.Z-win-x64-Setup.exe`). Never re-sign upstream OSS binaries (`HIDMaestro.Core.dll`, `usbip.exe`, `libusbip.dll`, `resources.dll`, `usbip2_ude.*`, `usbip2_filter.*`); SignPath terms explicitly allow bundling unsigned or upstream-signed OSS dependencies inside signed packages.
  3. **Uniform PE file metadata**: SignPath Foundation enforces File Metadata Restrictions requiring all signed binaries to share `ProductName = EtherBus` and the exact release `ProductVersion`.
     - *Codebase finding*: `windows/Directory.Build.props` already sets `<Product>EtherBus</Product>` and `<Version>` for `EtherBus.Service.exe` and `EtherBus.UI.exe`, whereas `packaging/windows/CustomActions/EtherBus.CustomActions.csproj` does **not** import `Directory.Build.props` (leaving its version at `1.0.0.0` and product at `EtherBus.CustomActions`). Importing `<Product>EtherBus</Product>`, `<Company>EtherBus</Company>`, and passing `-p:Version=$ver` to `EtherBus.CustomActions.csproj` fixes this before onboarding.
  4. **Zero proprietary binaries in archives**: Already satisfied. `VC_redist.x64.exe` is downloaded at install time by Burn from Microsoft's CDN (`RemotePayload`), not bundled in EtherBus archives.

## 3. Cryptographic Signing Order (`ServiceHash` + WiX v5 MSI + WiX v5 Burn `Setup.exe`)

- **Decision**: Execute a deterministic 4-stage signing sequence inside `build-windows` when `vars.ENABLE_WINDOWS_SIGNING == 'true'`. The sequence keeps MSI `ServiceHash` integrity intact and keeps Burn signatures valid for install, repair, and uninstall.
- **Rationale**:
  1. At MSI compile time, `packaging/windows/EtherBus.Installer.wixproj` stores the `ServiceHash` (`SHA256` of `EtherBus.Service.exe`) in `eb_svc_sha256` for `InstallUsbIpDriver` and `ConfigureService` to check at run time. Signing changes the executable, so `EtherBus.Service.exe`, `EtherBus.UI.exe`, `EtherBus.CustomActions.CA.dll`, `Install-EtherBus.ps1`, and `Uninstall-EtherBus.ps1` MUST be signed **before** compiling the MSI or packaging `-portable.zip`.
  2. `EtherBus-vX.Y.Z-win-x64.msi` MUST be signed **before** building `EtherBus.Bundle.wixproj`, so the embedded MSI inside `Setup.exe` is signed.
  3. Per WiX v5 Burn architecture and SignPath's `artifact-configuration/reference` (which supports `<pe-file>`, `<msi-file>`, `<powershell-file>`, and `<zip-file>`, with no composite `<wix-bundle-file>` element), WiX Burn caches the stripped engine (`engine.exe`) in `%ProgramData%\Package Cache` for Modify/Repair/Uninstall UAC prompts. Therefore, `Setup.exe` MUST install the pinned WiX CLI (`dotnet tool install --global wix --version 5.0.2`), detach `engine.exe` (`wix burn detach`), sign `engine.exe`, reattach (`wix burn reattach`), and sign the final `EtherBus-vX.Y.Z-win-x64-Setup.exe`. All 4 stages standardize on `<zip-file>` root SignPath artifact configurations to align cleanly with `actions/upload-artifact@v7`'s default archive behavior.
  4. Every signed output is verified immediately in CI with PowerShell `Get-AuthenticodeSignature` (requiring `Status == 'Valid'`, `SignerCertificate.Subject` matching `CN=SignPath Foundation`, and non-null `TimeStamperCertificate`) before proceeding to the next stage or `publish-release`.
- **Alternatives considered**:
  - *Single-pass SignPath `<msi-file>` nested PE signing*: Breaks `eb_svc_sha256` because signing `EtherBus.Service.exe` inside an already-built MSI changes its SHA-256 hash relative to the MSI `Property` table.
  - *Signing only outer `Setup.exe` without detaching `engine.exe`*: Leaves Add/Remove Programs uninstall and repair showing "Unknown publisher" on UAC prompts, which violates `SC-001`.
- **Timeout & UX note**: Because each SignPath Foundation signing request requires manual approval in the SignPath Web UI, set `wait-for-completion-timeout-in-seconds: 1800` (30 minutes) on each `submit-signing-request` step so a maintainer has comfortable time to inspect and approve requests during a release.

## 4. Android Release Certificate Continuity Gate

- **Decision**: Keep the existing Android signing keystore workflow in `.github/workflows/release.yml`, and add a mandatory fail-closed check verifying that `apksigner verify --print-certs` reports the exact pinned SHA-256 certificate digest (`5c6eda765be8f1e9bb65cf19a52e81c64c3bf0b8365b716d62d4258757e788b4`) before uploading `android-artifacts`.
- **Rationale**: Prevents accidental keystore rotation or secret misconfiguration from ever publishing an APK that breaks in-place upgrades for installed NVIDIA Shield and Obtainium users (`SC-006`).
- **Alternatives considered**:
  - *Migrating the Android key to Azure Key Vault with `jsign`*: The [key custody decision](spec.md#clarifications) keeps the existing keystore to avoid another service and retain the `$0/mo` signing budget.

## 5. Pure Functional Validation Helpers (`EtherBus.Core` / PowerShell Verification)

- **Decision**: Add pure, unit-tested verification helpers in `EtherBus.Core` (or standalone PowerShell verification script tested in CI) for:
  - `ReleaseSigningPolicy.ValidateAuthenticodeResult(...)` (checking `Status == "Valid"`, subject contains `SignPath Foundation`, valid RFC 3161 timestamp present).
  - `ReleaseSigningPolicy.ValidateAndroidSignerFingerprint(string apksignerOutput, string expectedSha256Hex)` (extracting and comparing the SHA-256 signer digest case-insensitively).
- **Rationale**: Aligns with Constitution Article I (Functional Core, Imperative Shell) so signature and fingerprint parsing rules have deterministic unit tests independent of live SignPath credentials.

## 6. Post-Signing Checksums, Provenance, and WinGet Readiness

- **Decision**: Keep `publish-release` unchanged in responsibility: it downloads the final signed Windows artifacts + Linux `.deb`s + verified Android `.apk`, generates `SHA256SUMS.txt` strictly over the final signed files (`FR-004`), attests `SHA256SUMS.txt` via `actions/attest@v4` (SLSA Build L2), and flips `--draft=false` atomically (triggering GitHub Immutable Releases).
- **WinGet sequencing**: Once the first SignPath-signed release publishes and passes clean Windows 11 VM verification (`SC-001` & `SC-005`), generate and validate the `EtherBus.EtherBus` manifest with `wingetcreate` + `winget validate` and submit to `microsoft/winget-pkgs`.
