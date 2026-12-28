# WinGet submission

EtherBus is **not yet available through WinGet**. Submission to `microsoft/winget-pkgs` is waiting for [Windows Authenticode signing](../../specs/003-release-code-signing/spec.md). Until then, download the installer from [GitHub Releases](https://github.com/daVinci2793/etherbus/releases/latest).

Schema and local `winget validate` checks passed against the public `v2.1.0` MSI. They covered the `Microsoft.VCRedist.2015+.x64` `>= 14.40.33810.0` dependency and silent installation of the WHQL-signed driver with `INSTALLFLAG_NONINTERACTIVE`.

To submit after signing:

1. Wait until the signed MSI is published at a publicly accessible, immutable URL.
2. Generate release-specific manifests with Microsoft's `wingetcreate new`. Use package identifier `EtherBus.EtherBus`, machine scope, the x64 MSI (`InstallerType: wix`) and the metadata extracted from that exact installer.
3. In the installer manifest, add `Microsoft.VCRedist.2015+.x64` (`MinimumVersion: 14.40.33810.0`) under `Dependencies.PackageDependencies`. With that dependency, WinGet automatically installs the Visual C++ x64 runtime that `usbip-win2` requires before it runs the MSI.
4. Verify the MSI's SHA-256 against the release checksums and attestation.
5. Validate the generated manifest with `winget validate`.
6. Keep the generated manifests outside the source tree and review the version, URL, ProductCode, and UpgradeCode before submitting.

Publication and installation acceptance testing are release gates in [the audit register](../../docs/AUDIT-REMEDIATION.md).

Reference: [Microsoft package-manifest guidance](https://learn.microsoft.com/windows/package-manager/package/manifest).
