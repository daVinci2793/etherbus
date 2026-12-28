# Quickstart & Validation Guide: Automated Zero-Secret Release Code Signing (`003-release-code-signing`)

## 1. Local Pre-Flight Validation (Before SignPath Onboarding)

1. Verify `EtherBus.CustomActions.csproj` and Windows solution binaries share uniform `ProductName = EtherBus` and `ProductVersion`:
   ```powershell
   .\dev.ps1 win-publish
   .\dev.ps1 win-bundle
   foreach ($p in @(
       'dist\EtherBus-win-x64\EtherBus.Service.exe',
       'dist\EtherBus-win-x64\EtherBus.UI.exe',
       'packaging\windows\CustomActions\bin\Release\net48\EtherBus.CustomActions.CA.dll'
   )) {
       (Get-Item $p).VersionInfo | Select-Object FileName, ProductName, ProductVersion
   }
   ```
   Expected: Every entry reports `ProductName = EtherBus` and matching `ProductVersion`.

2. Run pure functional unit tests and formatting checks:
   ```powershell
   .\dev.ps1 test-all
   .\dev.ps1 style-check
   ```
   Expected: All `.NET` and Android tests pass, including `ReleaseSigningPolicy` Authenticode/timestamp/publisher and Android fingerprint-continuity tests.

3. Verify `Verify-ReleaseSignatures.ps1` fails closed on an unsigned local build:
   ```powershell
   .\windows\scripts\Verify-ReleaseSignatures.ps1 -Paths 'dist\EtherBus-v2.1.0-win-x64.msi' -ExpectedPublisher 'CN=SignPath Foundation'
   ```
   Expected: Non-zero exit code reporting `NotSigned`.

## 2. SignPath Foundation Onboarding Steps (Maintainer Action)

1. Confirm `README.md` contains the `## Code signing policy` section and `docs/CODE-SIGNING.md` is merged to `main`.
2. Confirm GitHub MFA is enabled on `@daVinci2793`.
3. Apply for a Free Open Source subscription at `https://signpath.org/` referencing `https://github.com/daVinci2793/etherbus` (GPL v3.0, already released at `v2.1.0`).
4. Once approved by SignPath Foundation:
   - Install the SignPath GitHub App on `daVinci2793/etherbus` and link the GitHub.com Trusted Build System.
   - Register the 3 artifact configurations from `contracts/signing-pipeline-contract.md` (`etherbus-pe-zip`, `etherbus-msi`, `etherbus-burn-pe`).
   - Configure the repository variables (`SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_SIGNING_POLICY_SLUG`, `ENABLE_WINDOWS_SIGNING=true`) and the `SIGNPATH_API_TOKEN` secret.

## 3. End-to-End Signed Release Validation (First Signed Release)

1. Merge the Release Please PR to trigger `.github/workflows/release.yml`.
2. Approve the signing requests in the SignPath Web UI when prompted.
3. Confirm `publish-release` succeeds, uploads all signed assets + `SHA256SUMS.txt`, passes `actions/attest@v4`, and locks the Immutable Release.
4. On a clean Windows 11 machine (or disposable Hyper-V VM):
   - Verify SLSA provenance: `gh attestation verify EtherBus-vX.Y.Z-win-x64-Setup.exe --repo daVinci2793/etherbus`
   - Verify signatures & timestamps on `Setup.exe`, `.msi`, installed `EtherBus.Service.exe`, and `EtherBus.UI.exe` via `Verify-ReleaseSignatures.ps1` (exit `0`).
   - Launch `Setup.exe` interactively and verify UAC shows **`SignPath Foundation`** (not "Unknown publisher").
   - Launch Uninstall from Add/Remove Programs and verify the uninstall UAC prompt ALSO shows **`SignPath Foundation`** (proving detached Burn `engine.exe` was signed).
5. On the NVIDIA Shield, install the published release APK in place and confirm paired PC credentials remain intact.
6. Generate, validate, and submit the WinGet manifest (`EtherBus.EtherBus`) per `packaging/winget/README.md`.
