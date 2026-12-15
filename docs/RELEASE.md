# EtherBus CI/CD & Automated Release Process

EtherBus uses a single-path, PR-driven CI/CD model backed by GitHub Actions and **Release Please** (`googleapis/release-please-action@v5`).

Published release assets MUST come from this workflow. Local runner output is for
development and installation testing; it is not uploaded as a replacement for a
failed CI build.

## Day-to-Day Development Flow

1. Create a feature or fix branch from `main` (for example, `feat/linux-host` or `fix/tray-icon`).
2. Commit using **Conventional Commits**:
   - `fix: ...` -> bumps patch (`2.0.0` -> `2.0.1`)
   - `feat: ...` -> bumps minor (`2.0.0` -> `2.1.0`)
   - `feat!: ...` or `BREAKING CHANGE:` footer -> bumps major (`2.0.0` -> `3.0.0`)
   - `chore:`, `docs:`, `ci:`, `refactor:` -> no release bump on their own (grouped cleanly into the next release changelog)
3. Open a Pull Request targeting `main`.
   - `.github/workflows/ci.yml` runs Windows `.NET 10` tests and Release build, portable Linux tests, live IPC authorization, Debian lint/shell/unit checks, and Android tests, native Debug APK and lint.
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
   - `resolve-release` validates the shared version bounds (`major <= 255`, `minor < 100`, `patch < 100`) and requires the tag SHA to equal the workflow event SHA. The minor/patch limits keep Android's version-code formula unambiguous.
   - Three parallel platform jobs build directly from that exact commit SHA:
     - **`build-windows`**: Fetches `HIDMaestro-v2.4.2.zip`, verifies SHA-256 of both the archive and `HIDMaestro.Core.dll`, runs xUnit tests, publishes ReadyToRun binaries, packages the portable ZIP (including `HIDMaestro.Core.dll`), and builds the WiX v5 `.msi`.
     - **`build-linux-deb`**: Builds and validates Debian `.deb` packages for both `amd64` and `arm64`.
     - **`build-android`**: Runs JVM unit tests, decodes the release keystore from GitHub Secrets, builds the R8-minified signed APK, verifies its signature with `apksigner verify --print-certs`, and removes the temporary keystore file in an `if: always()` cleanup step.
   - **`publish-release`** downloads all build artifacts, generates `SHA256SUMS.txt`, attests every listed artifact, uploads assets to the Draft release, and flips `--draft=false` only after every platform and provenance step succeeds.

## Recovery & Manual Re-Run

To rebuild an existing draft after a transient failure, dispatch the workflow on
the release tag itself:

```powershell
gh workflow run release.yml --ref v2.1.0 -f tag=v2.1.0
```

The dispatch ref and input tag must identify the same commit so attestation
provenance names the source actually built. Published releases are immutable;
the workflow refuses to replace their assets.

## Provenance and repository prerequisites

The release target is **SLSA Build L2**, with signed hosted-build provenance.
Verify a downloaded asset on a public release with:

```powershell
gh attestation verify .\EtherBus-v2.1.0-win-x64.msi --repo daVinci2793/etherbus
```

The repository enforces GitHub artifact attestations automatically when public
(`github.event.repository.private == false`), and on private repositories with
GitHub Enterprise Cloud when repository variable `ENABLE_ATTESTATIONS=true` is
set (mirroring `ENABLE_CODEQL=true`). When enabled, a failed attestation leaves
the release unpublished as a draft. User-owned private repositories on Free,
Pro, or Team plans skip the attestation API step and publish verified
`SHA256SUMS.txt` digests. Attestations establish build provenance; Windows
Authenticode and APT signing are separate work tracked in Spec 003.

Release publication runs the Windows formatting and custom-action checks, Linux
portable tests and Debian package/IPC checks, and Android Spotless and lint gates
on the exact release commit before uploading assets. Publication uses a
tag-scoped concurrency group and re-checks the tag commit SHA and draft status
immediately before upload.

Actions are pinned to verified commit SHAs. Dependabot proposes updates for Actions,
NuGet (including `packaging/windows/CustomActions`), Gradle and container images.
CodeQL builds C#, Kotlin and the JNI bridge separately; repositories must switch
from GitHub Code Scanning Default Setup to Advanced Setup before enabling this
workflow so SARIF uploads do not collide. Private repositories also enable the
required Code Security capability and set `ENABLE_CODEQL=true`; public
repositories run it automatically.

References: [GitHub attestations](https://docs.github.com/en/actions/concepts/security/artifact-attestations),
[compiled-language CodeQL](https://docs.github.com/en/code-security/how-tos/find-and-fix-code-vulnerabilities/manage-your-configuration/codeql-for-compiled-languages),
[GitHub rulesets](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/about-rulesets),
and [immutable releases](https://docs.github.com/en/code-security/concepts/supply-chain-security/immutable-releases).

## Repository governance and merge protection

The public repository enforces two active GitHub Repository Rulesets plus
release and disclosure controls:

- **Branch ruleset (`Protect main`, target `~DEFAULT_BRANCH`)**:
  - Blocks branch deletion and force pushes.
  - Requires changes to arrive through Pull Requests (`required_approving_review_count: 0` while solo-maintained, dismissing stale approvals on new pushes and requiring review-thread resolution).
  - Requires all six GitHub Actions checks (`integration_id: 15368`) to pass:
    `windows-dotnet10`, `linux-systemd-daemon`, `android-tv`,
    `analyze (csharp, windows-latest)`, `analyze (java-kotlin, ubuntu-latest)`,
    and `analyze (c-cpp, ubuntu-latest)`.
  - Enforces a native `code_scanning` merge gate for `CodeQL` blocking
    `high_or_higher` security alerts and analysis errors.
  - Grants `Repository Admin` `pull_request`-scoped bypass so direct pushes to
    `main` remain blocked while Release Please PRs can be merged cleanly.
- **Tag ruleset (`Protect release tags`, target `refs/tags/v*`)**:
  - Blocks deletion and updates on all `v*` release tags with no bypass actors.
  - Leaves tag creation unrestricted so `release-please` can create new
    `vX.Y.Z` tags with `GITHUB_TOKEN`.
- **Immutable releases**: Enabled so every newly published release (after
  `publish-release` flips `--draft=false`) permanently locks its tag and assets
  and emits a GitHub release attestation.
- **Security & merge ergonomics**: Secret Scanning, Push Protection, Private
  Vulnerability Reporting, Vulnerability Alerts, Auto-Merge, and the Update
  Branch button are enabled.

## Required GitHub Secrets

Configured via `gh secret set` (never committed to git):

- `KEYSTORE_BASE64`: Base64-encoded Android release keystore (`etherbus-local-release.jks`)
- `KEYSTORE_PASSWORD`: Keystore password
- `KEY_ALIAS`: Signing key alias (`etherbus`)
- `KEY_PASSWORD`: Signing key password
