# EtherBus CI/CD & Automated Release Process

Merging the **Release Please** pull request (`googleapis/release-please-action@v5`) starts the GitHub Actions builds for that release. Published assets MUST come from this workflow. If a build fails, [rerun the workflow on the release tag](#recovery--manual-re-run) rather than uploading a local test build.

## Day-to-Day Development Flow

1. Create a feature or fix branch from `main` (for example, `feat/linux-host` or `fix/tray-icon`).
2. Commit using **Conventional Commits**:
   - `fix: ...` bumps the patch version (`2.0.0` -> `2.0.1`).
   - `feat: ...` bumps minor (`2.0.0` -> `2.1.0`).
   - `feat!: ...` or a `BREAKING CHANGE:` footer bumps major (`2.0.0` -> `3.0.0`).
   - `docs:`, `ci:`, `build:`, `perf:`, and `refactor:` don't bump the version on their own; their changes are grouped into the next release's changelog. `chore:` commits are hidden from the changelog.
3. Open a pull request against `main`.
   - `.github/workflows/ci.yml` runs the Windows `.NET 10` tests and Release build, the portable Linux tests, live IPC authorization, and the Debian lint, shell and unit checks. For Android it runs the tests, the native Debug APK build and lint.
4. GitHub deletes the source branch automatically when you merge the PR into `main`.

## Automated Release Flow

Every merge to `main` triggers `.github/workflows/release.yml`:

1. **Release PR Management (`release-please`)**:
   - Release Please reads the commits since the last tag and opens or updates a single Release PR (`chore(main): release X.Y.Z`).
   - That PR updates `CHANGELOG.md`, `.release-please-manifest.json`, `windows/Directory.Build.props`, and `android/app/build.gradle.kts` together.
   - Android `versionCode` is computed from SemVer (`major * 10000 + minor * 100 + patch`), so every release strictly increases `versionCode`.
   - Release Please uses `GITHUB_TOKEN` rather than a long-lived personal access token. If GitHub displays **Approve workflows to run** on the release PR, select it to start the checks before merging.
2. **Atomic Draft-then-Publish Release**:
   - When you merge the Release PR, Release Please creates the git tag (`vX.Y.Z`) and a **Draft** GitHub Release.
   - `resolve-release` checks the shared version bounds (`major <= 255`, `minor < 100`, `patch < 100`). It also requires the tag SHA to equal the workflow event SHA. The minor and patch limits keep Android's version-code formula unambiguous.
   - Four parallel build and verification jobs run directly from that exact commit SHA:
     - **`build-windows`**: Fetches `HIDMaestro-v2.4.2.zip` and verifies the SHA-256 of both the archive and `HIDMaestro.Core.dll`. It runs xUnit tests, publishes ReadyToRun binaries, packages the portable ZIP (including `HIDMaestro.Core.dll`), and builds the WiX v5 `.msi` and Burn `Setup.exe`.
     - **`verify-linux`**: Runs the portable Linux `.NET 10` tests, Debian packaging/lint checks, and live Unix domain socket IPC authorization smoke test.
     - **`build-linux-deb`**: Builds and validates Debian `.deb` packages for both `amd64` and `arm64`.
     - **`build-android`**: Runs JVM unit tests, decodes the release keystore from GitHub Secrets, and builds the R8-minified signed APK. It verifies the signature with `apksigner verify --print-certs`, and an `if: always()` cleanup step removes the temporary keystore file.
   - **`publish-release`** downloads all build artifacts, generates `SHA256SUMS.txt`, attests every listed artifact, and uploads the assets to the Draft release. It flips `--draft=false` only after every platform and provenance step succeeds.

## Recovery & Manual Re-Run

To rebuild an existing draft after a transient failure, dispatch the workflow on the release tag itself:

```powershell
gh workflow run release.yml --ref v2.1.0 -f tag=v2.1.0
```

The dispatch ref and the input tag must point to the same commit, so that attestation provenance names the source that was actually built. Published releases are immutable, and the workflow refuses to replace their assets.

## Provenance and repository prerequisites

Releases target **SLSA Build L2** with signed hosted-build provenance. To verify an asset downloaded from a public release, run:

```powershell
gh attestation verify .\EtherBus-v2.1.0-win-x64.msi --repo daVinci2793/etherbus
```

The workflow requires GitHub artifact attestations for public repositories (`github.event.repository.private == false`). A failed attestation leaves the release in draft. For private repositories on GitHub Enterprise Cloud, set `ENABLE_ATTESTATIONS=true` to require the same checks. Private repositories on Free, Pro, or Team plans skip the attestation API and publish verified `SHA256SUMS.txt` digests.

Attestations identify the workflow and commit that produced a file. [Spec 003](../specs/003-release-code-signing/spec.md) describes the separate Windows Authenticode plan and the decision to defer a signed APT repository.

Before it uploads any assets, release publication runs these gates on the exact release commit: the Windows formatting and custom-action checks, the Linux portable tests and Debian package/IPC checks, and the Android Spotless and lint gates. Publication uses a tag-scoped concurrency group. Immediately before upload, it checks the tag's commit SHA and draft status again.

Actions are pinned to verified commit SHAs. Dependabot proposes updates for Actions, NuGet (including `packaging/windows/CustomActions`), Gradle and container images. CodeQL builds C#, Kotlin and the JNI bridge separately. Before you enable the CodeQL workflow, switch the repository from GitHub Code Scanning Default Setup to Advanced Setup so the SARIF uploads don't collide. Public repositories run CodeQL automatically. Private repositories must also enable the required Code Security capability and set `ENABLE_CODEQL=true`.

References: [GitHub attestations](https://docs.github.com/en/actions/concepts/security/artifact-attestations), [compiled-language CodeQL](https://docs.github.com/en/code-security/how-tos/find-and-fix-code-vulnerabilities/manage-your-configuration/codeql-for-compiled-languages), [GitHub rulesets](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/about-rulesets), and [immutable releases](https://docs.github.com/en/code-security/concepts/supply-chain-security/immutable-releases).

## Repository governance and merge protection

The public repository enforces two active GitHub Repository Rulesets plus release and disclosure controls:

- **Branch ruleset (`Protect main`, target `~DEFAULT_BRANCH`)**:
  - Blocks branch deletion and force pushes.
  - Requires changes to arrive through pull requests, with `required_approving_review_count: 0` while the project has one maintainer. New pushes dismiss stale approvals, and review threads must be resolved.
  - Requires all six GitHub Actions checks (`integration_id: 15368`) to pass: `windows-dotnet10`, `linux-systemd-daemon`, `android-tv`, `analyze (csharp, windows-latest)`, `analyze (java-kotlin, ubuntu-latest)`, and `analyze (c-cpp, ubuntu-latest)`.
  - Enforces a native `code_scanning` merge gate: `CodeQL` security alerts at `high_or_higher` and analysis errors block the merge.
  - Grants `Repository Admin` a `pull_request`-scoped bypass, so Release Please PRs can still be merged while direct pushes to `main` stay blocked.
- **Tag ruleset (`Protect release tags`, target `refs/tags/v*`)**:
  - Blocks deletion and updates on all `v*` release tags with no bypass actors.
  - Leaves tag creation open, so `release-please` can still create new `vX.Y.Z` tags using `GITHUB_TOKEN`.
- Immutable releases are enabled. After `publish-release` flips `--draft=false`, each newly published release permanently locks its tag and assets and emits a GitHub release attestation.
- Secret Scanning, Push Protection, Private Vulnerability Reporting, Vulnerability Alerts, Auto-Merge, and the Update Branch button are enabled.

## Required GitHub Secrets

Set these secrets with `gh secret set` and never commit them to git:

- `KEYSTORE_BASE64`: Base64-encoded Android release keystore (`etherbus-local-release.jks`)
- `KEYSTORE_PASSWORD`: Keystore password
- `KEY_ALIAS`: Signing key alias (`etherbus`)
- `KEY_PASSWORD`: Signing key password
