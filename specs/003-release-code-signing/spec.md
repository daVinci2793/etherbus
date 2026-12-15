# Feature Specification: Automated Zero-Secret Release Code Signing

**Feature Branch**: `003-release-code-signing`

**Created**: 2026-12-14

**Status**: Planned (Paused - Awaiting Public Project Reputation for SignPath Foundation)

**Input**: User description: "Zero-secret automated release code signing across EtherBus release artifacts (eliminating Unknown Publisher warnings on Windows, enabling WinGet submission, and addressing Linux and Android signing trust and key continuity) following Spec Kit."

## Clarifications

### Session 2026-12-14

- Q: Which Windows signing provider and public publisher identity should EtherBus use for release installers and executables? -> A: Option A - SignPath Foundation (Free OSS, publisher displayed as "SignPath Foundation", preserves maintainer personal name privacy, requires published code-signing policy and manual release approval).
- Q: Should Spec 003 include hosting a GPG-signed Linux APT repository now, or keep Spec 003 focused on Windows signing and WinGet while Linux stays on GitHub Release `.deb` packages with SLSA provenance? -> A: Option A - Defer hosted Linux APT repository to a future spec; keep Linux on GitHub Release `.deb` packages with `SHA256SUMS.txt` and SLSA Build L2 provenance.
- Q: Should Spec 003 keep the existing Android release signing workflow unchanged for continuity, or also migrate the Android keystore into an external vault/HSM provider now? -> A: Option A - Keep existing Android release signing unchanged with an automated certificate fingerprint continuity gate (`5C:6E:DA:76:...`) and documented offline keystore backup.
- Q: How should automated releases behave before SignPath Foundation completes onboarding approval (which typically takes 1 to 2 weeks after applying)? -> A: Option A - Gate Windows signing activation on an explicit repository enablement switch so releases can ship while awaiting SignPath approval, and enforce strict fail-closed signing on every release once enabled.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Trusted Windows Installation Without Unknown Publisher Warnings (Priority: P1)

A Windows user downloads the EtherBus installer or portable archive from GitHub Releases and runs it on a standard Windows 11 machine. Windows displays a verified publisher identity on the elevation prompt and file digital signature properties rather than "Unknown publisher", every shipped executable and installer verifies cleanly against a publicly trusted certificate with a long-lived cryptographic timestamp, and the standalone installer qualifies for community package-manager submission (WinGet) without unsigned-binary validation blocks.

**Why this priority**: Windows desktop users face the highest install friction today because unsigned installers trigger Windows Defender SmartScreen and "Unknown publisher" UAC warnings, and unsigned packages risk stalling automated WinGet community validation.

**Independent Test**: Download a published Windows release (`Setup` bootstrapper, standalone installer, and portable archive) onto a clean Windows 11 machine, verify every executable and installer reports a valid trusted digital signature with a verified timestamp, confirm the elevation prompt shows the expected verified publisher name, and confirm silent installation succeeds.

**Acceptance Scenarios**:

1. **Given** a published EtherBus Windows release, **When** a user inspects digital signatures on the bootstrapper, standalone installer, background service executable, and desktop UI executable, **Then** every file displays a valid publicly trusted signature with a valid timestamp so signatures remain valid after certificate expiration.
2. **Given** a Windows 11 machine with standard User Account Control enabled, **When** a user launches the EtherBus setup executable, **Then** Windows displays the verified publisher identity instead of "Unknown publisher".
3. **Given** a published signed standalone Windows installer, **When** its checksum and signature are validated against the published release manifest and provenance attestation, **Then** the published binary passes automated verification with zero integrity mismatches.

---

### User Story 2 - Zero-Secret, Human-Approved Release Signing Pipeline (Priority: P1)

A project maintainer merges a release pull request to publish a new version of EtherBus. Automated release builds compile and test the exact release commit, request signing using ephemeral federated identity credentials with no long-lived private signing keys stored in repository secrets, and require explicit maintainer approval before any release artifact is cryptographically signed and published.

**Why this priority**: Storing long-lived code-signing private keys or passwords in repository secrets creates a high-value compromise target and violates zero-secret operational security.

**Independent Test**: Trigger a release from a tagged commit, verify that untrusted pull requests and branch builds cannot request signing, verify that release signing pauses until authorized maintainer approval is granted, confirm zero long-lived signing private keys exist in repository configuration, and confirm that any signing failure halts publication cleanly with the release remaining an unpublished draft.

**Acceptance Scenarios**:

1. **Given** an untrusted contributor pull request or non-release branch build, **When** automated checks run, **Then** the workflow has no access to signing credentials or signing approvals.
2. **Given** a release build triggered from a valid release tag, **When** signing is requested, **Then** signing only proceeds for artifacts built from that exact tagged commit after authorized approval, and a signing failure prevents partial or unsigned publication.
3. **Given** a published signed release, **When** a user verifies published checksums and build provenance, **Then** the published checksums match the final signed release files (not pre-signing intermediates).

---

### User Story 3 - Android Release Signing Continuity & Key Safety (Priority: P2)

An existing NVIDIA Shield or Android TV user upgrades EtherBus (manually or via Obtainium) from `v2.1.0` to a newer signed release without losing pairing state or encountering signature-mismatch install failures, while maintainer signing keys remain protected against accidental loss or exposure.

**Why this priority**: Android releases are already signed and working cleanly; preserving uninterrupted upgrade compatibility for installed devices is mandatory whenever signing infrastructure evolves.

**Independent Test**: Install a prior signed Android release on an Android TV device, pair it with a PC, upgrade in place to the newly published release APK, and verify the upgrade succeeds without uninstalling and preserves existing pairing credentials.

**Acceptance Scenarios**:

1. **Given** a device running an earlier signed EtherBus release, **When** the user installs a newly published release APK, **Then** Android accepts the in-place upgrade and preserves existing paired host credentials.
2. **Given** a newly published Android release APK, **When** verified with standard Android signature checks, **Then** all required APK signature schemes verify cleanly against the documented EtherBus Android certificate fingerprint.

---

### Edge Cases

- What happens if signing fails midway after some binaries are signed and others fail? Publication MUST abort atomically and keep the release as an unpublished draft; mixed signed/unsigned release sets MUST NEVER be published.
- What happens if a signing certificate expires after a release is published? Every signed Windows binary MUST include a trusted cryptographic timestamp so existing releases remain valid indefinitely after certificate expiry.
- What happens if a signing provider or timestamp server is temporarily unreachable during a release? The release MUST fail closed as a draft and support safe re-dispatch on the exact release tag without creating duplicate partial releases.
- What happens if a Windows bootstrapper wraps an unsigned inner installer or unsigned service executable? Every nested Windows executable and installer payload MUST be signed before outer packaging so neither the bootstrapper, installer, nor installed binaries trigger unsigned warnings.
- What happens if a maintainer wants to verify public-privacy hygiene on the signing certificate? The chosen Windows signing model MUST align with the maintainer's privacy requirements regarding whether a personal legal name appears on public release certificates.
- What happens if a signing key is compromised or needs rotation? A documented revocation and key-rotation procedure MUST exist for every signing trust domain before first production signing.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Every published Windows executable and installer artifact (background service binary, desktop UI binary, installer custom-action payload, standalone installer package, and interactive setup bootstrapper) MUST be cryptographically signed with a publicly trusted Windows code-signing identity and a trusted timestamp.
- **FR-002**: Windows release signing MUST use the SignPath Foundation Free OSS signing program so public release certificates identify `SignPath Foundation` (keeping maintainer personal legal identity off public certificates), with a published repository code-signing policy and explicit manual release approval before signing completes.
- **FR-003**: Release signing MUST NOT store long-lived Windows private signing keys in repository secrets; signing requests MUST authenticate via short-lived federated identity tokens or an external HSM-backed managed signing service (such as SignPath's submitter-only `SIGNPATH_API_TOKEN`, which holds zero private key material and requires independent GitHub origin verification plus explicit manual release approval).
- **FR-004**: Checksums (`SHA256SUMS.txt`) and build-provenance attestations MUST be computed over the final signed release artifacts immediately prior to atomic draft publication, never over pre-signing intermediates.
- **FR-005**: Signing privileges MUST be strictly isolated to release publication workflows executing on verified release tags; pull requests and non-release branch builds MUST NOT be able to request or obtain signed artifacts.
- **FR-006**: Windows signing activation MUST be controlled by an explicit repository enablement switch so releases remain unblocked while awaiting SignPath Foundation onboarding approval. Once enabled, the release pipeline MUST fail closed if any required signature, certificate-chain, or timestamp verification check fails, leaving the GitHub Release unpublished as a draft.
- **FR-007**: Linux `.deb` packages MUST remain covered by final `SHA256SUMS.txt` digests and SLSA Build L2 provenance attestations on GitHub Releases; standing up an OpenPGP-signed APT repository is explicitly out of scope for Spec 003 and deferred to a dedicated future specification.
- **FR-008**: Android release signing MUST keep the existing signing workflow unchanged to preserve uninterrupted upgrade continuity for installed Shield and Obtainium devices, and MUST verify that every released APK matches the pinned EtherBus Android signing certificate SHA-256 fingerprint (`5C:6E:DA:76:5B:E8:F1:E9:BB:65:CF:19:A5:2E:81:C6:4C:3B:F0:B8:36:5B:71:6D:62:D4:25:87:57:E7:88:B4`) before publication. Migrating Android key custody to an external cloud vault is out of scope for Spec 003.
- **FR-009**: Repository documentation MUST publish a clear code-signing policy (covering what is signed, who approves releases, how users verify signatures, and how revocation or key rotation is handled) before publishing the first signed release.
- **FR-010**: Once signed Windows installers are published and verified on a clean Windows 11 machine, the project MUST validate and submit the signed standalone installer to WinGet (`EtherBus.EtherBus`) with its Visual C++ x64 dependency declared.

### Key Entities *(include if feature involves data)*

- **Signing Trust Domain**: An independent cryptographic trust boundary for a target platform (Windows Authenticode, Linux package metadata, Android APK, and cross-platform build provenance), each with its own verification semantics, lifecycle, and revocation plan.
- **Release Signing Request**: A bounded, auditable request linking an exact release tag, commit identity, and set of unsigned build outputs to an approval gate and signed output set.
- **Published Verification Bundle**: The immutable set of final signed artifacts, `SHA256SUMS.txt`, and build-provenance attestations published atomically when a draft release is finalized.
- **Code Signing Policy**: Public maintainer documentation stating signing eligibility, approval roles, user verification steps, and key revocation/rotation procedures.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% of published Windows executables and installers in a release pass Windows signature and timestamp verification with zero "Unknown publisher" UAC prompts on a clean Windows 11 machine (noting that initial SmartScreen reputation warnings are tracked separately under Assumptions).
- **SC-002**: Zero long-lived Windows private signing keys or key passwords exist in repository files or repository secrets.
- **SC-003**: 100% of published release checksums and build-provenance attestations match the final signed release artifacts downloadable by end users.
- **SC-004**: Any simulated signing outage or unapproved pull-request signing attempt fails closed with 0% unauthorized signatures issued and 0% partially signed releases published.
- **SC-005**: The signed Windows standalone installer passes WinGet automated validation and installs cleanly with zero user prompts on a fresh Windows 11 system.
- **SC-006**: Existing Android TV installations upgrade in place to newly published releases with 100% preservation of paired host credentials.

## Assumptions

- The repository (`daVinci2793/etherbus`) remains public under GNU GPL v3.0 with GitHub Immutable Releases, `Protect main`, `Protect release tags`, and SLSA Build L2 artifact attestations enabled.
- Windows runtime prerequisites (Microsoft Visual C++ 2015–2022 Redistributable x64) remain fetched from Microsoft's official signed distribution rather than bundled as proprietary binaries inside EtherBus archives, preserving pure OSI-licensed release composition.
- Third-party WHQL-signed kernel drivers (`usbip2_ude.sys`/`usbip2_ude.cat`) and MIT-licensed `HIDMaestro.Core.dll` retain their existing upstream signatures and SHA-256 pinning rather than being re-signed by EtherBus.
- Initial Windows SmartScreen warnings may still appear briefly on brand-new releases until publisher reputation stabilizes, depending on the selected certificate provider.
- **SignPath Foundation Eligibility Gate (Deferred Activation)**: Per `https://signpath.org/terms`, SignPath Foundation requires verifiable public project reputation (community adoption, download history, GitHub insights, or external discussions) before granting free code-signing certificates for executable desktop installers. EtherBus satisfies all technical, licensing, privacy, and build-verifiability terms, and Spec 003 implementation is intentionally paused until public project reputation matures or an alternative provider (such as Microsoft Azure Artifact Signing) is selected.

