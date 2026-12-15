# Signing Pipeline & Policy Contract (`003-release-code-signing`)

## 1. Repository Configuration Contract (Variables & Secrets)

| Kind | Name | Required When | Purpose |
| --- | --- | --- | --- |
| Repo Variable | `ENABLE_WINDOWS_SIGNING` | Optional (`'true'` to activate) | Explicit enablement switch (`FR-006`). When unset or not `'true'`, Windows signing stages are skipped cleanly. |
| Repo Variable | `SIGNPATH_ORGANIZATION_ID` | `ENABLE_WINDOWS_SIGNING == 'true'` | SignPath Foundation organization UUID (non-secret identifier). |
| Repo Variable | `SIGNPATH_PROJECT_SLUG` | `ENABLE_WINDOWS_SIGNING == 'true'` | SignPath project slug (default: `etherbus`). |
| Repo Variable | `SIGNPATH_SIGNING_POLICY_SLUG` | `ENABLE_WINDOWS_SIGNING == 'true'` | SignPath release signing policy slug (default: `release-signing`). |
| Repo Secret | `SIGNPATH_API_TOKEN` | `ENABLE_WINDOWS_SIGNING == 'true'` | Low-privilege SignPath submitter API token (cannot sign without GitHub origin verification + manual SignPath approval; zero private key material). |
| Repo Secrets | `KEYSTORE_BASE64`, `KEYSTORE_PASSWORD`, `KEY_ALIAS`, `KEY_PASSWORD` | Always | Existing Android release signing credentials (unchanged, verified against pinned SHA-256 `5C:6E:DA:76:...`). |

## 2. SignPath Artifact Configurations Contract

Three SignPath XML artifact configurations are registered in the SignPath project, all standardized on `<zip-file>` root elements to match `actions/upload-artifact@v7`'s default reliable ZIP upload behavior:

1. **`etherbus-pe-zip`** (Stage 1: `<zip-file>` containing first-party PE files and install scripts):
   - Signs strictly: `EtherBus.Service.exe`, `EtherBus.UI.exe`, `EtherBus.CustomActions.CA.dll`, `Install-EtherBus.ps1`, `Uninstall-EtherBus.ps1`.
   - File metadata restriction on PE files: `ProductName == "EtherBus"`.
   - Explicitly excludes all third-party OSS binaries (`HIDMaestro.Core.dll`, `usbip.exe`, `libusbip.dll`, `resources.dll`, `drivers/*`).
2. **`etherbus-msi`** (Stage 2: `<zip-file>` wrapping `<msi-file>`):
   - Signs `EtherBus-vX.Y.Z-win-x64.msi` with SHA-256 Authenticode + RFC 3161 timestamp.
3. **`etherbus-burn-pe`** (Stages 3 & 4: `<zip-file>` wrapping `<pe-file>`):
   - Signs detached Burn `engine.exe` and final reattached `EtherBus-vX.Y.Z-win-x64-Setup.exe` with SHA-256 Authenticode + RFC 3161 timestamp.

## 3. Post-Signing Verification Script Contract (`windows/scripts/Verify-ReleaseSignatures.ps1`)

```powershell
.\windows\scripts\Verify-ReleaseSignatures.ps1 `
    -Paths @('dist\EtherBus-v2.2.0-win-x64.msi', 'dist\EtherBus-v2.2.0-win-x64-Setup.exe') `
    -ExpectedPublisher 'CN=SignPath Foundation'
```

- Exits `0` if and only if EVERY path exists, `Get-AuthenticodeSignature` returns `Status == 'Valid'`, `SignerCertificate.Subject` contains `$ExpectedPublisher`, and `TimeStamperCertificate` is non-null.
- Exits non-zero with exact diagnostic details on any failure, aborting `build-windows` before `publish-release` can run.

## 4. Android Signer Continuity Contract (`.github/workflows/release.yml`)

In `build-android`, immediately after `"$APKSIGNER" verify --print-certs "$APK"`:
- Parse `Signer #1 certificate SHA-256 digest:` and assert case-insensitive exact equality with `5c6eda765be8f1e9bb65cf19a52e81c64c3bf0b8365b716d62d4258757e788b4`.
- Abort `build-android` with exit `1` on mismatch or missing digest.

## 5. Public Code Signing Policy Contract (`README.md` & `docs/CODE-SIGNING.md`)

- `README.md` MUST include a top-level `## Code signing policy` section containing:
  1. Attribution: `Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)`.
  2. Team roles: Committers and reviewers (`@daVinci2793`), Approvers (`@daVinci2793`).
  3. Privacy statement: `This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.`
  4. Link to `docs/CODE-SIGNING.md` detailing verification commands, revocation/rotation procedures, and upstream dependency trust boundaries.
