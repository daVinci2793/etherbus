<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/branding/etherbus-banner-dark.svg">
  <img alt="EtherBus - Open-Source USB over IP" src="docs/assets/branding/etherbus-banner-light.svg" width="100%">
</picture>

EtherBus is an open-source USB/IP and persistent virtual gamepad stack for Windows 11, Linux, and Android TV. It shares USB devices over a private LAN or WireGuard tunnel and keeps virtual gamepads connected to the PC while the physical controllers sleep or charge.

[Downloads](https://github.com/daVinci2793/etherbus/releases/latest) · [Quickstart](#quickstart) · [Controller support](#platforms-and-gamepad-support) · [Network security](#security-and-network-boundary)

![The Windows Devices page shows a serial adapter attached over USB/IP and two controllers assigned to Player 1 and Player 2 on the same Raspberry Pi.](docs/assets/screenshots/windows-ui-devices.png)

## Why EtherBus

The Raspberry Pi in the screenshot has a USB serial adapter and two wireless controllers. **Attach** forwards the adapter over USB/IP so Windows can load its usual driver and assign it a COM port. Use the same option for a racing wheel, flight stick, or audio interface that needs its own driver.

The controllers use **Virtual Slot** because some games only look for gamepads at launch. The EtherBus service creates both virtual gamepads when it starts, so you can launch a two-player game with both controllers still on their chargers. You can pick them up in either order if they have different hardware IDs or [distinct serial numbers](#two-controllers-of-the-same-model).

For basic USB forwarding between two Linux machines, you can use the kernel's `usbip` tools directly. [VirtualHere](https://www.virtualhere.com/usb_client_software) is a commercial alternative with macOS support.

## Quickstart

Download the [release packages](https://github.com/daVinci2793/etherbus/releases/latest) for the **host** where the devices connect (Linux or Android TV) and the **client** that uses them (Windows 11 or Linux).

If you stream a game from your PC to a Shield and plug the controllers into the Shield, the Shield is the EtherBus host even though it's the Moonlight client.

Before sharing devices, [restrict access](#security-and-network-boundary) to a trusted LAN or VPN. **Anyone who can reach the USB/IP port (TCP 3240) can attach an exported device without pairing.**

### 1. Set up the host

#### Android TV or NVIDIA Shield

<a href="https://apps.obtainium.imranr.dev/redirect?r=obtainium://app/%7B%22id%22%3A%22com.etherbus.android%22%2C%22url%22%3A%22https%3A%2F%2Fgithub.com%2FdaVinci2793%2Fetherbus%22%2C%22author%22%3A%22daVinci2793%22%2C%22name%22%3A%22EtherBus%22%7D"><img src="docs/assets/badges/get-it-on-obtainium.png" alt="Get it on Obtainium" height="48"></a>

In Obtainium, add `https://github.com/daVinci2793/etherbus` to get updates from GitHub Releases. For a manual installation, [check the signing certificate](docs/PACKAGING.md#3-android-tv--shield-apk-cometherbusandroid) before sideloading `EtherBus-v*-android-release.apk` (`com.etherbus.android`).

Start the server in EtherBus and grant USB permission for each device you want to use. Turn on sharing for devices you want to export over USB/IP. Virtual slots on Android TV require a [USB XInput controller](#platforms-and-gamepad-support).

#### Linux, including Raspberry Pi OS

Install `dotnet-runtime-10.0` from the [feed for your distribution](docs/LINUX.md) and download the `.deb` for your architecture (`arm64` for 64-bit Raspberry Pi OS, `amd64` for x64). Run the appropriate command in a directory containing just that package:

```bash
# Debian or Raspberry Pi OS
sudo apt update && sudo apt install ./etherbus-service_*.deb usbip kmod

# Ubuntu 24.04 LTS
sudo apt update && sudo apt install ./etherbus-service_*.deb linux-tools-common \
  "linux-tools-$(uname -r)" "linux-modules-extra-$(uname -r)"
```

For a gamepad host, create `/etc/etherbus/hub.json` as root. Replace `192.0.2.10` with the host's LAN or VPN address and `192.0.2.7` with the PC's address on that network:

```json
{
  "schemaVersion": 1,
  "role": "host",
  "bindAddresses": ["192.0.2.10"],
  "allowedClientCidrs": ["192.0.2.7/32"],
  "allowlistRules": []
}
```

EtherBus finds USB and Bluetooth gamepads through Linux's `evdev` interface. Leave `allowlistRules` empty for virtual slots only. To export USB devices as well, add a [rule for each device](docs/LINUX.md#allowlistrules-fields). The package includes an example at `/usr/share/doc/etherbus-service/hub.json.example`.

The host needs the `usbip-host` module even if you only use gamepads. Load it now and at boot, then check the configuration before restarting the service:

```bash
sudo modprobe usbip-host
printf 'usbip-host\n' | sudo tee /etc/modules-load.d/etherbus-host.conf >/dev/null
sudo etherbus-cli config validate && sudo systemctl restart etherbus.service
```

To run [status queries and client commands](docs/LINUX.md#headless-administration-etherbus-cli) without `sudo`, run `sudo usermod -aG etherbus "$USER"` and log back in. Only add trusted users, since this group can also control USB devices and gamepads. Hub administration (`pair`, `peers revoke`, and `detach`) requires root.

### 2. Install the client (your PC)

#### Windows 11 (x64)

Run `EtherBus-v*-win-x64-Setup.exe` to install the desktop app and `EtherBusService`. Setup downloads the Microsoft Visual C++ 2015-2022 Redistributable (x64) if it's missing.

- The Windows installer is unsigned, so SmartScreen and UAC may show "Unknown publisher". You can [verify the build](#verify-a-release) before running it.
- Setup installs two drivers: Microsoft WHQL-signed `usbip-win2` kernel drivers (`usbip2_ude` and `usbip2_filter`, for raw USB/IP) and HIDMaestro's self-signed UMDF2 virtual gamepad driver along with its signing certificate (for persistent virtual slots). Uninstalling EtherBus leaves installed driver packages in place; see [Security model](docs/SECURITY-MODEL.md#4-trusted-installation-paths) and [Packaging](docs/PACKAGING.md#windows-lifecycle) for details and removal.
- The firewall rule for incoming gamepad input defaults to `LocalSubnet`. See [Packaging](docs/PACKAGING.md) for routed peers, WireGuard, and Tailscale.
- For unattended installs, run `.\EtherBus-v<version>-win-x64-Setup.exe /install /quiet /norestart`. You can also install the runtime with `winget install Microsoft.VCRedist.2015+.x64` and then run `msiexec /i EtherBus-v<version>-win-x64.msi /qn /norestart`.
- The portable `.zip` skips service and driver installation; virtual gamepads still require the drivers and Administrator rights (or the installed service).

#### Linux client

Install the [Linux package and prerequisites](docs/LINUX.md) on the PC. Without `hub.json`, `etherbus.service` runs as a headless client. Use `"role": "both"` if the same PC also hosts devices.

The package loads `vhci-hcd` and `uinput` at boot through `/usr/lib/modules-load.d/etherbus.conf`. To use them before the next reboot, run `sudo modprobe -a vhci-hcd uinput` and restart `etherbus.service` if you've already configured slots.

### 3. Pair the client with the host (TCP 3246)

Both hosts require pairing for virtual gamepads and remote configuration. The Windows app also needs to pair before it can list devices on a Linux host, even for USB/IP. If you're using the Linux `usbip` tools directly, skip to [step 4](#4-share-a-device-and-check-that-it-works).

On the host, open **Settings > Pair a PC** on Android TV or run `sudo etherbus-cli pair` on Linux. Keep the SHA-256 certificate fingerprint and single-use, six-digit code in view. Compare all 64 hex digits of the fingerprint on the PC with the host's copy before entering the code. When pairing a Linux host, enter the fingerprint and code from `etherbus-cli pair` even if the client prompt mentions Android.

- **Windows:** In **Settings**, enter the host's IP and click **Pair Host**. After pairing, enter the address under **Devices** and click **Query Host**, even if an earlier query showed the host with an empty list. For Android TV, you can also use **Scan LAN** and click **Pair** on the host card.
- **Linux:** Run `sudo etherbus-service --pair 192.0.2.10` with your host's address (omit `sudo` if you're in the `etherbus` group). Type `MATCH` after verifying the fingerprint, then enter the code.

### 4. Share a device and check that it works

#### Windows

- For USB/IP, click **Attach** next to a device on the **Devices** tab. Check **Attached on this PC** or Device Manager, or run `& "$env:ProgramFiles\EtherBus\usbip.exe" port` in PowerShell.
- For a gamepad, click **Virtual Slot** next to the controller under **Devices**, or assign it on **Gamepads** and click **Apply Changes**. While the controller is awake and sending input, look for **Active** on Windows and either **Synced** in `etherbus-cli status` on a Linux hub or **STREAMING** on Android TV (sleeping controllers show **Idle** on Windows and **ASLEEP / WAITING** on Android TV).

To check a two-player setup, expand **Test** on both slots and let both controllers go to sleep. Wake the second controller first and check that moving its stick registers only under **Player 2** in the [input tester](#gamepad-slots-and-the-live-input-tester).

#### Sunshine and Moonlight

If EtherBus handles all your controllers, turn off [controller input in Sunshine](https://github.com/SunshineStream/Sunshine/blob/master/docs/configuration.md#controller) (`controller = disabled`) so the game doesn't see each controller twice. On an Android TV box running both EtherBus and Moonlight, turn off Moonlight's **Xbox 360/One USB gamepad driver** so EtherBus can open the USB devices.

#### Linux USB/IP

With `vhci-hcd` loaded, run `usbip list` against your host (`192.0.2.10` here). Use the bus ID from the listing to attach the device, in this case `1-1.3`:

```bash
sudo usbip list -r 192.0.2.10
sudo usbip attach -r 192.0.2.10 -b 1-1.3
```

#### Linux virtual gamepads

After pairing, load `uinput` with `sudo modprobe uinput` and configure the slots:

1. Stop `etherbus.service`.
2. If `/var/lib/etherbus/state.json` doesn't exist, create it as `root:root` with mode `0600`: `sudo install -m 0600 -o root -g root /dev/null /var/lib/etherbus/state.json`.
3. Add `config.gamepadSlots` and keep any existing `favorites`. Swap the example IP and `VID:PID` for your paired host and controller (you can read a controller's `VID:PID` on a Linux host from `/proc/bus/input/devices`, or `lsusb` for USB devices). `"profile": 0` selects the Xbox 360 profile emulated by Linux `/dev/uinput`. When two identical `VID:PID` controllers report different USB serial numbers, add `"boundSerial"` to tell them apart.
4. Start `etherbus.service`.

A minimal `state.json` with one slot:

```json
{
  "favorites": [],
  "config": {
    "gamepadSlots": [
      {
        "slotIndex": 1,
        "label": "Player 1",
        "profile": 0,
        "boundHostIp": "192.0.2.10",
        "boundHardwareId": "1234:5678"
      }
    ]
  }
}
```

To confirm the virtual pad mounted, run `grep -i "EtherBus Virtual Pad" /proc/bus/input/devices` and `journalctl -u etherbus.service -n 20`. The host should also show **Synced** in `etherbus-cli status` (Linux) or **STREAMING** (Android TV), and you can watch live input with `evtest`.

### Verify a release

Public releases include `SHA256SUMS.txt` and GitHub build attestations (SLSA Build L2). Check a download's hash against `SHA256SUMS.txt` (`sha256sum -c --ignore-missing SHA256SUMS.txt` on Linux, or `Get-FileHash` in PowerShell), or verify its hosted-build attestation with GitHub CLI:

```bash
gh attestation verify EtherBus-v<version>-win-x64-Setup.exe --repo daVinci2793/etherbus
```

## Platforms and gamepad support

| Platform | Role | Installation |
| --- | --- | --- |
| Windows 11 (x64) | Client | `Setup.exe`, standalone `.msi`, or portable `.zip` |
| Linux (x64 or arm64) | Client, host, or `both` | Debian `.deb` with `systemd` and `etherbus-cli` |
| Android TV, including NVIDIA Shield | Host | Signed `.apk` |

### Physical controllers on the host

**Linux** exposes USB and paired Bluetooth controllers under `/dev/input/event*`. The [gamepad service](docs/LINUX.md#headless-linux-gamepad-streaming-evdev---udp-3245) maps buttons from the Xbox (`xpad`), PlayStation (`hid-playstation`), Nintendo (`hid-nintendo`), and generic HID (`hid-generic`) drivers to a common layout.

**Android TV** reads USB XInput devices through `UsbManager`. Virtual slots require an interface with `Class 255 / Subclass 93 / Protocol 1` and 20-byte Xbox 360-style reports (`00 14 ...`). Android clears held input after about two seconds without a report, so controllers that report continuously work best. For a physical DualSense or Switch Pro connected by USB, use **Attach** instead.

### Virtual controllers on the PC

The PC can mount one to four virtual gamepads:

- **Windows 11:** [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) (UMDF2) emulates an Xbox 360, Xbox One/Series, DualSense, or Switch Pro with rumble. Windows assigns XInput player numbers (`P1` through `P4`) system-wide, so another controller already connected to the PC can offset those numbers.
- **Linux:** `etherbus.service` creates a `/dev/uinput` gamepad with axes, buttons, a D-pad, and `EV_FF` rumble.

### Two controllers of the same model

EtherBus normally identifies a controller by its `VID:PID`. If two on the same host share that ID, they need distinct serial numbers to use separate slots. The Linux host reports serials when available. For manual assignments, set `boundSerial` on each slot in `state.json` while the service is stopped, then restart it. On Windows, edit `%ProgramData%\EtherBus\state.json` as Administrator; on Linux, edit `/var/lib/etherbus/state.json` as root.

## Security and network boundary

| Port | Carries | Protection |
| --- | --- | --- |
| TCP 3240 | USB/IP data | Plaintext by protocol design. Any peer that can reach this port can import an exported device without pairing. |
| TCP and UDP 3241 | Android TV discovery | Plaintext and read-only. |
| TCP 3246 | Pairing, remote metrics, policy updates and gamepad lease sync | Certificate-pinned TLS 1.2 or 1.3 with single-use 6-digit pairing codes and per-client bearer tokens. See [Control pairing](docs/CONTROL-PAIRING.md). |
| UDP 3245 | Gamepad input (56-byte frames) and rumble (36-byte frames) | A 128-bit truncated HMAC-SHA256 tag (RFC 2104) on every frame, monotonic sequence and session-epoch replay checks, and a dead-man neutralizer (500 ms by default, checked every 100 ms). Frames are authenticated, not encrypted. |

Revoking a PC's pairing ends its control access and gamepad lease but leaves USB/IP exports accessible over TCP 3240. Restrict USB/IP and discovery to trusted peers with the host firewall. On a Linux hub, `allowedClientCidrs` in `hub.json` also limits which source addresses may connect to TCP 3240 and 3246. See [firewall rules for WireGuard and Tailscale](docs/LINUX.md#network-security-boundary-and-recovery).

The Windows app runs unprivileged (`asInvoker`) and talks to the Session 0 service over an ACL-restricted named pipe. On Linux, members of the `etherbus` group can use the local Unix domain socket for status and metrics queries and for client-side pairing, USB and gamepad commands. The three hub administration commands (`pair`, `peers revoke` and `detach`) require root, which the service checks as `uid == 0` through `SO_PEERCRED`.

USB mass storage devices (class `0x08`) stay local until you explicitly allow them on the host. See the [security model](docs/SECURITY-MODEL.md) for the rules on each platform.

## More screenshots

The screenshots use [RFC 5737](https://www.rfc-editor.org/rfc/rfc5737) example addresses (`192.0.2.x`) and placeholder device IDs.

### Gamepad slots and the live input tester

![Windows Gamepads page with the Xbox 360 and DualSense testers open. Player 1 has the left stick tilted up and right.](docs/assets/screenshots/windows-ui-gamepads.png)

The tester refreshes at 30 Hz, while the number next to each player shows how many input packets arrived per second. **Rumble Test** provides **Left (Heavy)**, **Right (Light)**, and **Dual Pulse** buttons that pulse the motors for 400 ms.

### Diagnostics and settings

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/windows-ui-diagnostics.png" alt="EtherBus Windows 11 Diagnostics tab showing local service metrics, paired Linux and Android TV remote telemetry, and Copy Redacted Diagnostics" width="100%" />
      <p><sub><b>Diagnostics</b> shows local service counters and named-pipe latency alongside metrics from paired hosts.</sub></p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/windows-ui-settings.png" alt="EtherBus Windows 11 Settings tab showing fingerprint-keyed Host Nicknames, Rename, Change IP migration, and driver status" width="100%" />
      <p><sub><b>Settings</b> lets you rename a host or update its address.</sub></p>
    </td>
  </tr>
</table>

If a host gets a new address, **Change IP** verifies its certificate fingerprint and credential before updating pairings, favorites, the default host, and gamepad slots. The nickname stays with the host because it belongs to the certificate rather than the IP address. Existing USB/IP attachments keep the old address until you detach them.

### Android TV / NVIDIA Shield

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/android-tv-server.png" alt="EtherBus Android TV USB/IP Server tab" width="100%" />
      <p><sub>Choose which USB devices to share on the <b>Server</b> tab.</sub></p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/android-tv-gamepads.png" alt="EtherBus Android TV Persistent Virtual Gamepads tab" width="100%" />
      <p><sub>Check slot assignments, input, and rumble on the <b>Gamepad</b> tab.</sub></p>
    </td>
  </tr>
</table>

### Linux hub CLI (`etherbus-cli`)

```bash
sudo etherbus-cli status       # Node role, usbip-host driver health, TLS fingerprint, active attaches
sudo etherbus-cli devices      # Physical USB topology, policy decisions, kernel state, active client IP
sudo etherbus-cli pair         # Print TLS fingerprint and mint a single-use 6-digit pairing code
sudo etherbus-cli peers list   # List paired TCP 3246 clients (revoke with: sudo etherbus-cli peers revoke <id>)
sudo etherbus-cli metrics      # Snapshot of local counters, gauges, and latency histograms
```

Redacted example session from a Debian 13 (`arm64`) WireGuard hub running v2.5.0 (addresses, fingerprints, and device IDs replaced with RFC 5737 placeholders):

```text
$ etherbus-cli status
Role: Both | HostActive: True | Driver: usbip-host kernel driver ready.
Bound: 1/16 | Active attaches: 1
TLS Cert SHA-256: a4b9c1d2 7f03e841 9c22ab10 5e4d3f88 19a0b7c2 66e14d39 80fc12a7 3d91e5b4
Gamepads: 2 detected | Lease: Synced (2/2 streaming -> 192.0.2.50:3245)

$ etherbus-cli devices
1-1.1  1234:5678  DeniedDefault  Unbound  -            Wireless Controller P1  [... port 1.1]
1-1.2  1234:5679  DeniedDefault  Unbound  -            Wireless Controller P2  [... port 1.2]
1-1.3  0525:a4a7  Allowed        Active   192.0.2.50   USB-UART Serial Adapter [... port 1.3]

$ sudo ss -tlnp | grep -E '3240|3246'
LISTEN 0  32  192.0.2.10:3240  0.0.0.0:*  users:(("EtherBus.Servic",pid=814))
LISTEN 0  32  192.0.2.10:3246  0.0.0.0:*  users:(("EtherBus.Servic",pid=814))
```

In the matching `wg0` `tshark` capture on that Debian 13 (`arm64`) hub, two controllers sent 12,467 frames at up to about 985 Hz (plus 855 TLS 1.3 control frames) with zero drops, out-of-order packets, or TCP retransmissions.

## Observability

By default EtherBus keeps diagnostics local. To inspect the service on this PC or query a paired host over TLS, run:

```powershell
# Windows: snapshot local counters and latency histograms
& "$env:ProgramFiles\EtherBus\EtherBus.Service.exe" --hub-cli metrics --json

# Windows: query sanitized runtime counters from a paired Linux or Android TV host over TLS 3246
& "$env:ProgramFiles\EtherBus\EtherBus.Service.exe" --hub-cli remote-metrics <host-ip> --json
```

```bash
# Linux: local snapshot and cross-node TLS 3246 metrics (run with sudo or as a member of the etherbus group)
sudo etherbus-cli metrics --json
sudo etherbus-cli remote-metrics <host-ip> --json
```

On Windows, the service writes structured event IDs to Event Viewer (`Application` / `EtherBusService`) and to ETW (`EtherBus-Service`). Linux logs go to `journald`, with optional JSON output through `ETHERBUS_LOG_FORMAT=json`.

To export data to a local OpenTelemetry collector, create an administrator-owned [`telemetry.json`](docs/LINUX.md#observability-and-diagnostics) with `"enabled": true` and `"otlpEndpoint": "http://127.0.0.1:4318"`. Save it as `%ProgramData%\EtherBus\telemetry.json` on Windows or `/etc/etherbus/telemetry.json` on Linux, then restart the service.

From the repository root, start Grafana LGTM with the EtherBus dashboards at `127.0.0.1:3000`:

```bash
docker compose -f docker/observability/docker-compose.lgtm.yml up -d
```

![Grafana LGTM telemetry captured from a 2-hour two-player co-op gaming session](docs/assets/screenshots/observability-grafana.png)

Over this two-hour co-op session, the Windows 11 client's session counter recorded about 4.8 million accepted UDP input frames and zero rejections, peaking at 1,080 packets per second combined. The IPC latency panel only has samples before and after the game while the desktop UI was open, and the Linux USB/IP panel is empty because the client ran Windows.

## Architecture

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/branding/etherbus-topology-dark.svg">
  <img alt="Linux and Android TV hosts connect to Windows 11 and Linux clients over a private network. USB/IP uses TCP 3240, gamepad input and rumble use UDP 3245, and pairing and control use TLS on TCP 3246." src="docs/assets/branding/etherbus-topology-light.svg" width="100%">
</picture>

**USB/IP** forwards control, bulk, and interrupt transfers through `usbip-win2` on Windows and `vhci_hcd` and `usbip-host` on Linux. Linux hubs detect hotplug events through `NETLINK_KOBJECT_UEVENT`. The Android TV `usbfs` bridge also handles isochronous transfers.

**Virtual gamepads** use a separate UDP stream for input from the host and rumble commands from the PC. Closing the Windows app leaves the slots mounted because the installed service runs in Session 0.

- `EtherBus.Core` (.NET 10) and `android:core` (Kotlin JVM) hold the protocol codecs, USB descriptor parsing, lease state and config validation, with xUnit and JUnit tests.
- `EtherBus.Service` is the background daemon: a Windows Session 0 service, a Linux `systemd` unit or a portable sidecar. It runs USB/IP, the virtual gamepad slots, TLS 3246 control and local IPC.
- `EtherBus.UI` is the Windows 11 Fluent WPF client. It runs unelevated as `asInvoker`, with PerMonitorV2 DPI awareness. Interactive controls carry UI Automation names, so screen readers can announce them.
- The Android TV app is Kotlin with Jetpack Compose for TV, backed by a native C `usbfs` JNI bridge (`usbfs_bridge.c`) and a direct `UsbManager` XInput streamer.

Further reading: [Architecture](docs/ARCHITECTURE.md) · [Control pairing](docs/CONTROL-PAIRING.md) · [Security model](docs/SECURITY-MODEL.md) · [Linux operation](docs/LINUX.md) · [Packaging](docs/PACKAGING.md)

## Development

```powershell
.\dev.ps1 doctor            # Verify local toolchain (.NET 10, JDK 21, Android SDK, adb)
.\dev.ps1 test-all          # Run all Windows (.NET 10 xUnit) and Android (:core + :app JVM) unit tests
.\dev.ps1 style-check       # Run .NET/Kotlin formatting checks and Android lint
.\dev.ps1 style-fix         # Apply .NET and Kotlin formatters
.\dev.ps1 win-publish       # Build ReadyToRun Windows release + portable ZIP
.\dev.ps1 win-msi           # Build WiX v5 MSI installer
.\dev.ps1 win-bundle        # Build WiX v5 Burn Setup.exe bootstrapper
.\dev.ps1 android-publish   # Build R8-minified Android Release APK
.\dev.ps1 linux-docker-test # Build and test EtherBus.Service in Linux Docker
```

`.editorconfig` and `windows/Directory.Build.props` enforce code style and analyzers at build time (`EnforceCodeStyleInBuild`). The Windows packaging tasks (`win-publish`, `win-msi`, `win-bundle`) expect the release-pinned `HIDMaestro.Core.dll` (`v2.4.2`) at `.tools\hidmaestro\HIDMaestro.Core.dll`; see [Release process](docs/RELEASE.md). Android tasks look for JDK 21 under `.tools\jdk\<jdk-folder>` and the Android SDK (platform, build-tools, platform-tools, NDK and CMake) under `.tools\android-sdk`. They run pinned Spotless and ktfmt checks that target JVM 17 bytecode.

## Bugs and feature requests

If you run into trouble, [open an issue](https://github.com/daVinci2793/etherbus/issues) with the version and operating system at each end. On Windows, **Diagnostics > Copy Redacted Diagnostics** removes IP addresses, hostnames, nicknames, fingerprints, and serial numbers from the export.

Report security problems [privately](SECURITY.md).

## License and attribution

EtherBus is licensed under the **GNU GPL v3.0** ([LICENSE](LICENSE)), and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists third-party components with their license texts. The project began as a fork and continuation of [USBAnywhere](https://github.com/oscarlosu-lab/USBAnywhere) and [USBAnywhere-Android](https://github.com/oscarlosu-lab/USBAnywhere-Android) by SnakeFoxu (`oscarlosu-lab`). It uses [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) (MIT), `usbip-win2` (BSD-2-Clause) and WPF-UI (MIT). The "Get it on Obtainium" badge is artwork from the [Obtainium](https://github.com/ImranR98/Obtainium) project, under GPL-3.0.
