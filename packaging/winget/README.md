# WinGet submission

Status: **Deferred until Spec 003 Windows Authenticode signing is in place.**
Schema and local `winget validate` checks passed against the public `v2.1.0`
MSI (including `Microsoft.VCRedist.2015+.x64` `>= 14.40.33810.0` and silent
WHQL-signed driver installation with `INSTALLFLAG_NONINTERACTIVE`), while
community submission to `microsoft/winget-pkgs` is intentionally deferred so
unsigned releases avoid Defender SmartScreen validation stalls.

When ready to submit after signing:

Generate release-specific manifests with Microsoft's `wingetcreate new` after
the signed MSI is published at a publicly accessible, immutable URL. Use package
identifier `EtherBus.EtherBus`, machine scope, x64 MSI (`InstallerType: wix`),
and the metadata extracted from that exact installer. Add
`Microsoft.VCRedist.2015+.x64` (`MinimumVersion: 14.40.33810.0`) under
`Dependencies.PackageDependencies` in the installer manifest so WinGet installs
the Visual C++ x64 runtime required by `usbip-win2` automatically before running
the MSI. Verify its SHA-256 against the release checksums and attestation, then
validate the generated manifest with `winget validate`.

Keep generated candidates outside the source tree. Review the version, URL,
ProductCode and UpgradeCode before explicitly submitting. Publication and
installation acceptance are release gates in [the audit register](../../docs/AUDIT-REMEDIATION.md).

Reference: [Microsoft package-manifest guidance](https://learn.microsoft.com/windows/package-manager/package/manifest).
