# Feature Specification (Seed / Backlog): Automated Zero-Secret Release Code Signing

**Feature ID**: `003-release-code-signing`
**Created**: 2026-12-10
**Status**: Seed / Backlog (Deferred; ready for `/speckit-specify` when prioritized)

## Goal

Eliminate "Unknown Publisher" warnings and provide end-to-end cryptographic artifact verification across all three EtherBus release platforms (Windows `.exe`/`.msi`, Linux `.deb`/APT, and Android `.apk`) using zero long-lived CI secrets.

## Recommended Platform Strategy (Per-Platform Trust Domains)

1. **Windows Authenticode (`.exe`, `.msi`)**:
   - **Homelab / Private Repo Phase**: Generate a non-exportable **RSA-3072** (or RSA-2048) keypair inside **Azure Key Vault** (Standard ~$0/mo or Premium FIPS 140-3 HSM $1-$5/mo), export CSR, sign with offline Smallstep **`step`** Root/Intermediate CA, merge full `.p7b` chain back into AKV, and sign digests from GitHub Actions via **Entra ID Federated Identity Credentials (OIDC)** + **`dotnet/sign`** (`AzureSignTool`) with an **RFC 3161** timestamp (`http://timestamp.digicert.com`).
   - **Public Repo Phase**: Swap cleanly (~5 lines in `release.yml`) to **SignPath Foundation** ($0/yr for qualifying GPL open-source projects) or **Microsoft Azure Artifact Signing** (~$9.99/mo Basic tier, native OIDC + `dotnet/sign`).
2. **Linux / Debian (`.deb` + APT Repository)**:
   - Dedicated **OpenPGP** key signing APT `InRelease` / `Release.gpg` distributed via `Signed-By: /etc/apt/keyrings/etherbus.gpg`.
3. **Android (`.apk`, `com.etherbus.android`)**:
   - Separate Android signing identity (v2/v3/v4 APK Signature Scheme via `apksigner` or AKV-backed `jsign` JCA provider) with continuity preserved for Obtainium / sideloaded upgrades.
4. **Supply-Chain Provenance (All Platforms)**:
   - Target **SLSA Build L2** using GitHub Artifact Attestations (`actions/attest`, Sigstore) in `.github/workflows/release.yml`. The workflow now includes the provenance gate; acceptance requires a reviewed successful release and verification of its downloaded assets.

## Mandatory Security Invariants (From Adversarial Review)

- **Custom Least-Privilege AKV RBAC**: Do NOT use built-in `Key Vault Crypto User` (which grants `keys/backup` and lacks certificate read). Use a custom role granting strictly `keys/sign/action`, `keys/read`, and `certificates/read`.
- **OIDC & Environment Isolation**: Scope Entra ID Federated Identity Credential to `environment: release`, enforce **Required Reviewer approval** + **Deployment tag policy (`v*.*.*`)**, and isolate signing into its own job separate from untrusted build/PR steps.
- **RSA Only for `dotnet/sign`**: `dotnet/sign` / Authenticode digest signing requires RSA PKCS#1 v1.5 (not ECDSA) and runs on `windows-latest`.
- **BYOCA Revocation Plan**: Publish a static CRL URL in `cRLDistributionPoints` (since `step-ca` passive revocation only blocks renewals) and document Root CA rotation.

## Normative & Informative References

- **RFC 3161**: *Internet X.509 Public Key Infrastructure Time-Stamp Protocol (TSP)*
- **Microsoft Entra ID Federated Identity Credentials**: <https://learn.microsoft.com/en-us/entra/workload-id/workload-identity-federation>
- **Azure Key Vault CSR & Chain Merge**: <https://learn.microsoft.com/en-us/azure/key-vault/certificates/create-certificate-signing-request>
- **`dotnet/sign` CLI**: <https://github.com/dotnet/sign>
- **Azure Artifact Signing**: <https://azure.microsoft.com/en-us/products/artifact-signing/>
- **SignPath Foundation (Free OSS Signing)**: <https://signpath.org/>
- **Debian `apt-secure(8)`**: <https://manpages.debian.org/stable/apt/apt-secure.8.en.html>
