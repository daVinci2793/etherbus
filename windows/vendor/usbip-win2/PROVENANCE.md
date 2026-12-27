# Vendored usbip-win2 binaries

- Upstream: https://github.com/vadimgrn/usbip-win2
- Release: `v.0.9.8.1` (file version `0.9.8.1`)
- License: BSD-2-Clause, from upstream `LICENSE.txt`. The full text is in `THIRD-PARTY-NOTICES.md` at the repository root.

The Windows packages ship the files below. Each row records the SHA-256 of the file as vendored and the Authenticode status observed when the manifest was written.

| File | SHA-256 | Authenticode |
|---|---|---|
| `usbip.exe` | `817da219fa153b4b37c3bc1aa8fcc63f33e046188c57cc3dd2c60a6ef0883c56` | Valid (Cloudyne Systems) |
| `libusbip.dll` | `f123ef5d288b817a890cbe39a3c2d212b3d8b1765c691c8703ccb76c7337986c` | Not signed by upstream |
| `resources.dll` | `4bfc862e5891d9b4c12a8ebd43d3ba871ebf94b65f7a00c22527c905949e0fff` | Not signed by upstream |
| `usb.ids` | `c3d04520dbf4a2e02aa43753dff35d3acbe44900984dba2de9d7344d4fe281ee` | Data file (see below) |
| `drivers/usbip2_ude.sys` | `abd4fc43dce40e027e4acc884cbfe92433e026206f6565c5ee5284a39441169a` | Valid (Microsoft Windows Hardware Compatibility Publisher) |
| `drivers/usbip2_ude.inf` | `1ae9e8dc497929de1a6be1291ae1dca6a19e7fd6c0351e8c266f65dd91f15073` | Driver package metadata |
| `drivers/usbip2_ude.cat` | `84dd6cc5985857adf1514a9ee202210ff3ee1384c9be40fd49d6810e23e25f3a` | Valid (Microsoft Windows Hardware Compatibility Publisher) |
| `drivers/usbip2_filter.sys` | `b93a5fc3c23d56f9b49634742374e32f269e53f764caa2d5fcb43e3259f7eced` | Valid (Microsoft Windows Hardware Compatibility Publisher) |
| `drivers/usbip2_filter.inf` | `b7fe01b04793d2f83cf3407601f2c835f1a10c2618e32a52c8fdef1da6b79bff` | Driver package metadata |
| `drivers/usbip2_filter.cat` | `f259d60bdb5ad9d7a976418bfc9156b788dfcec9b67c8d05d036eb03fb18ffe1` | Valid (Microsoft Windows Hardware Compatibility Publisher) |

`usb.ids` is the USB vendor and product name table. It is an unmodified upstream copy of the Linux USB ID Repository and is not part of the usbip-win2 release:

- Source: http://www.linux-usb.org/usb.ids (byte-identical to https://usb-ids.gowdy.us/usb.ids)
- Retrieved: 2026-12-20, 730648 bytes, SHA-256 `c3d04520dbf4a2e02aa43753dff35d3acbe44900984dba2de9d7344d4fe281ee`
- Version line: `# Version: 2026.11.25`, `# Date:    2026-11-25 20:34:02`
- License: the project states at http://www.linux-usb.org/usb-ids.html that the file is available under either the GNU General Public License (version 2 or later) or the 3-clause BSD License (GPL-2.0-or-later OR BSD-3-Clause). The file header itself carries no license text, and the GitHub mirror https://github.com/usbids/usbids ships a GPL-3.0 `LICENSE` file that differs from the project page. The page names no copyright holder.
- EtherBus redistributes it under the BSD-3-Clause option, which is compatible with the EtherBus GPLv3 license. The BSD-3-Clause text is in `THIRD-PARTY-NOTICES.md`.

To refresh `usb.ids`, download it again and keep the bytes unmodified. Then update the retrieval date, version line and hash here and in `THIRD-PARTY-NOTICES.md`. Nothing else pins this hash: `Package.wxs`, `release.yml` and `dev.ps1` refer to the file by name only.

## Verifying a file

```powershell
Get-FileHash windows\vendor\usbip-win2\usbip.exe -Algorithm SHA256
Get-AuthenticodeSignature windows\vendor\usbip-win2\usbip.exe | Format-List Status, SignerCertificate
```

## Updating

1. Download the `USBip-<version>-x64.exe` installer from the upstream release page and extract the files above.
2. Replace the vendored copies, then update the version, hashes and signature columns in this file.
3. Repeat the driver installation acceptance test on a clean Windows 11 machine, because the installer's custom action hashes these files into the MSI.
