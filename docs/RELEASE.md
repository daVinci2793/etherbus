# EtherBus CI/CD & Automated Release Process

EtherBus uses a single-path, PR-driven CI/CD model backed by GitHub Actions and **Release Please** (`googleapis/release-please-action@v5`).

## Day-to-Day Development Flow

1. Create a feature or fix branch from `main` (for example, `feat/linux-host` or `fix/tray-icon`).
2. Commit using **Conventional Commits**:
   - `fix: ...` -> bumps patch (`1.2.2` -> `1.2.3`)
   - `feat: ...` -> bumps minor (`1.2.2` -> `1.3.0`)
   - `feat!: ...` or `BREAKING CHANGE:` footer -> bumps major (`1.2.2` -> `2.0.0`)
   - `chore:`, `docs:`, `ci:`, `refactor:` -> no release bump on their own (grouped cleanly into the next release changelog)
3. Open a Pull Request targeting `main`.
   - `.github/workflows/ci.yml` automatically runs Windows `.NET 10` tests & Release build, Linux `amd64` `.deb` build validation, and Android `:core` + `:app` unit tests + Debug APK build.
4. Merge the PR into `main` (branches auto-delete on merge).

## Automated Release Flow

Every merge to `main` triggers `.github/workflows/release.yml`:

1. **Release PR Management (`release-please`)**:
   - Release Please inspects commits since the last tag and opens (or updates) a single Release PR (`chore(main): release X.Y.Z`).
   - That PR updates `CHANGELOG.md`, `.release-please-manifest.json`, `windows/Directory.Build.props`, and `android/app/build.gradle.kts` in lockstep.
   - Android `versionCode` is computed deterministically from SemVer (`major * 10000 + minor * 100 + patch`), so every release strictly increases `versionCode`.
   - Note: Because Release Please uses `GITHUB_TOKEN` (no long-lived PAT required), GitHub displays a one-click **Approve workflows to run** button on the Release PR if you want CI checks to run on it before merging.
2. **Atomic Draft-then-Publish Release**:
   - When you merge the Release PR, Release Please creates the git tag (`vX.Y.Z`) and a **Draft** GitHub Release.
   - `resolve-release` validates SemVer and Windows Installer (`MSI`) version bounds (`major/minor <= 255`, `patch <= 65535`) and resolves the exact commit SHA.
   - Three parallel platform jobs build directly from that exact commit SHA:
     - **`build-windows`**: Fetches `HIDMaestro-v2.4.2.zip`, verifies SHA-256 of both the archive and `HIDMaestro.Core.dll`, runs xUnit tests, publishes ReadyToRun binaries, packages the portable ZIP (including `HIDMaestro.Core.dll`), and builds the WiX v5 `.msi`.
     - **`build-linux-deb`**: Builds and validates Debian `.deb` packages for both `amd64` and `arm64`.
     - **`build-android`**: Runs JVM unit tests, decodes the release keystore from GitHub Secrets, builds the R8-minified signed APK, verifies its signature with `apksigner verify --print-certs`, and removes the temporary keystore file in an `if: always()` cleanup step.
   - **`publish-release`** downloads all build artifacts, generates `SHA256SUMS.txt`, uploads all assets to the Draft release, and flips `--draft=false` so the release becomes public atomically only after every platform succeeds.

## Recovery & Manual Re-Run

If a release build ever fails due to a transient runner or network issue after the tag was already created, trigger `.github/workflows/release.yml` via **Actions -> Release -> Run workflow** (`workflow_dispatch`) and enter the existing tag (for example, `v1.3.0`). The workflow resolves that exact tag SHA, rebuilds all platforms, uploads assets to the draft release, and publishes it.

## Required GitHub Secrets

Configured via `gh secret set` (never committed to git):
- `KEYSTORE_BASE64`: Base64-encoded Android release keystore (`etherbus-local-release.jks`)
- `KEYSTORE_PASSWORD`: Keystore password
- `KEY_ALIAS`: Signing key alias (`etherbus`)
- `KEY_PASSWORD`: Signing key password
