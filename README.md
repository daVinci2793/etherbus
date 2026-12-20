<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/branding/etherbus-banner-dark.svg">
  <img alt="EtherBus - Open-Source USB over IP" src="docs/assets/branding/etherbus-banner-light.svg" width="100%">
</picture>

EtherBus is an open-source USB/IP and persistent virtual gamepad stack for Windows 11, Linux, and Android TV. It shares physical USB devices across a private LAN or WireGuard tunnel using standard USB/IP, and keeps virtual controllers mounted on the client PC so wireless gamepads hold stable slots across sleep, dock, and wake cycles.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/branding/etherbus-topology-dark.svg">
  <img alt="EtherBus protocol schematic: Linux and Android TV USB/IP Hosts connect over a private LAN or WireGuard via TCP 3240 (plaintext USB/IP data), TCP 3246 (pinned TLS 1.2/1.3 control), and UDP 3245 (HMAC-SHA256 gamepad input and rumble from Linux evdev and Android TV) to Windows 11 or Linux Clients" src="docs/assets/branding/etherbus-topology-light.svg" width="100%">
</picture>

<p>
  <img src="docs/assets/screenshots/windows-ui-devices.png" alt="EtherBus Windows 11 Devices view showing paired hosts offering virtual gamepad slots and an attached Linux USB/IP serial adapter" width="100%" />
  <br /><sub><b>Windows 11 Desktop UI (Devices)</b>: Paired hosts offering virtual gamepad slots alongside an attached Linux USB/IP serial adapter. Screenshots use RFC 5737 (<code>192.0.2.x</code>) documentation addresses and placeholder IDs.</sub>
</p>

## Why EtherBus

Standard USB/IP works well for wired peripherals such as steering wheels, HOTAS flight sticks, serial adapters, and audio interfaces. Wireless gamepads behave differently: dongles and controllers sleep, re-enumerate on USB, and drop handles in games that bind controllers at launch.

EtherBus supports both workflows in one service:

1. **Generic USB over IP (`TCP 3240`)**: Forwards Control, Bulk, Interrupt, and (through Android's C `usbfs` JNI bridge) Isochronous transfers into native OS drivers (`usbip-win2` on Windows, `vhci_hcd` and `usbip-host` on Linux), with Linux `NETLINK_KOBJECT_UEVENT` hotplug support.
2. **Persistent Virtual Gamepad Slots (`UDP 3245`, optional)**: Mounts 1 to 4 virtual controllers in Windows Session 0 via [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) (UMDF2, MIT) or `/dev/uinput` (`EV_FF` rumble) on Linux. Physical gamepads on Linux hubs (`evdev`, with consistent button mapping across Xbox, PlayStation, and Nintendo kernel drivers plus `EV_FF` rumble) and Android TV (direct `UsbManager` XInput) stream HMAC-SHA256 authenticated input frames and reverse force-feedback rumble while virtual slots stay mounted across sleep and recharge cycles.
3. **Built-in Diagnostics & Peer Management (Windows Desktop UI)**:
   - **Live Input Tester & 400 ms Rumble Bench**: Inline per-slot visualizer on the Gamepads page showing real-time sticks, triggers, vector D-pad and face glyphs for the active profile, Hz/drop telemetry, and 400 ms Left/Right/Dual motor tests.
   - **Diagnostics & Redacted Export**: Live local service metrics plus remote host telemetry over TLS `3246`, with one-click export that strips IPs, hostnames, nicknames, fingerprints, and serial numbers.
   - **Host Nicknames & Verified IP Migration**: Fingerprint-keyed friendly names follow each paired peer across IP changes, and one-click IP migration verifies the peer's TLS fingerprint and credential at the new address before updating pairings, favorites, default host, and gamepad slots (active raw USB attachments stay on the previous address until detached).

### When to pick an alternative

- **Raw Linux `usbip` tools**: Better fit if you only share static wired devices between Linux machines and prefer zero extra daemon or control layer.
- **VirtualHere**: Better fit if you want a commercial closed-source product with macOS support and vendor-maintained builds.
- **EtherBus**: Built for open-source (GPL v3.0) USB/IP across Android TV, Linux, and Windows 11 when you also want persistent virtual gamepad slots, paired TLS control, and local diagnostics.

## Quickstart

Download the latest release packages from [GitHub Releases](https://github.com/daVinci2793/etherbus/releases/latest).

### 1. Install and start a Host (where USB devices plug in)

- **Android TV / NVIDIA Shield**: Sideload `EtherBus-v*-android-release.apk` (`com.etherbus.android`) or track GitHub Releases in Obtainium. Open EtherBus, start the server, grant USB permission for the devices you want to share, and toggle sharing on.
- **Linux (Debian, Ubuntu, Raspberry Pi OS; x64 or arm64)**: Install `dotnet-runtime-10.0` and the kernel USB/IP tools for your distribution (see [Linux operation](docs/LINUX.md) for the Microsoft runtime feed and Ubuntu `linux-modules-extra-$(uname -r)` steps):

```bash
# Debian / Raspberry Pi OS (use arm64 .deb on Pi/SBC)
sudo apt update && sudo apt install ./etherbus-service_<version>-1_amd64.deb usbip

# Ubuntu 24.04 LTS (kernel-matched usbip tools + usbip-host/vhci-hcd/uinput modules)
sudo apt update && sudo apt install ./etherbus-service_<version>-1_amd64.deb \
  "linux-tools-$(uname -r)" "linux-modules-extra-$(uname -r)"
```

Configure `/etc/etherbus/hub.json` from `/usr/share/doc/etherbus-service/hub.json.example` with `"role": "host"` (or `"both"`), replace `bindAddresses` with your host's local LAN or VPN interface IP, add your `allowlistRules`, load `usbip-host` (and persist it across reboots), and restart the service:

```bash
sudo modprobe usbip-host
printf 'usbip-host\n' | sudo tee /etc/modules-load.d/etherbus-host.conf >/dev/null
sudo systemctl restart etherbus.service
```

Add your user to the `etherbus` group (`sudo usermod -aG etherbus "$USER"` and log back in) to run read-only `etherbus-cli` queries (`status`, `devices`, `metrics`, `peers list`, `config validate`) and client-side `etherbus-service` commands without `sudo` (hub administration commands `pair`, `peers revoke`, and `detach` require `sudo`).

### 2. Install the Client (your PC)

- **Windows 11 (x64)**: Run `EtherBus-v*-win-x64-Setup.exe` interactively. `Setup.exe` downloads Microsoft Visual C++ 2015-2022 Redistributable (x64) automatically if missing for `usbip-win2`, installs `EtherBus.msi`, and registers `EtherBusService`.
  - *Signing note*: Windows binaries are currently unsigned, so Windows SmartScreen and UAC display an "Unknown publisher" warning until code signing is enabled.
  - *Routed VPNs / subnets*: Installer firewall rules default to `LocalSubnet`; see [Packaging](docs/PACKAGING.md) for routed-peer and WireGuard/Tailscale firewall scope overrides.
  - *Unattended / MSI automation*: `.\EtherBus-v<version>-win-x64-Setup.exe /install /quiet /norestart`, or pre-install `winget install Microsoft.VCRedist.2015+.x64` and run `msiexec /i EtherBus-v<version>-win-x64.msi /qn /norestart`.
- **Linux Client**: Install the `.deb` above (defaults to `role: client` and runs `etherbus.service` headless; there is no Linux desktop GUI). The package ships `/usr/lib/modules-load.d/etherbus.conf` to load `vhci-hcd` and `uinput` at boot; before rebooting, run `sudo modprobe -a vhci-hcd uinput` (and restart `etherbus.service` if slots are already configured).

### 3. Pair Client and Host (`TCP 3246`)

1. **On the Host**: Open **Settings -> Pair a PC** on Android TV, or run `sudo etherbus-cli pair` on a Linux host. Note the 64-hex SHA-256 TLS certificate fingerprint and the single-use 6-digit code.
2. **On Windows**: Open **EtherBus**. For Android TV, click **Scan LAN** (or enter the IP and click **Query Host**); for a Linux host, enter its IP and click **Query Host** (and click **Query Host** again after pairing if its device list was empty). Click **Pair**, verify the entire fingerprint matches out-of-band, and enter the 6-digit code.
3. **On a Linux client**: Run `sudo etherbus-service --pair <host-ip>` (or without `sudo` once in the `etherbus` group), compare the full fingerprint, type `MATCH`, and enter the 6-digit code.

### 4. Share a Device and Verify

- **Windows raw USB/IP path**: Click **Attach** next to a device on the **Devices** tab. Confirm it appears under **Attached on this PC** (and in Windows Device Manager or `& "$env:ProgramFiles\EtherBus\usbip.exe" port`).
- **Windows persistent gamepad path (Linux Hub or Android TV -> Windows)**: Click **Virtual Slot** on a discovered controller under **Devices** (or configure slots on the **Gamepads** tab). Confirm the slot shows **Active** on Windows (and **Synced** / streaming in `etherbus-cli status` on Linux or **STREAMING** on Android TV), then expand **Test** on the slot card to verify live sticks, triggers, buttons, and 400 ms rumble directly in the UI.
- **Linux client path**:
  - *Raw USB/IP*: After loading `vhci-hcd`, attach from a terminal with `sudo usbip list -r <host-ip>` and `sudo usbip attach -r <host-ip> -b <busid>`.
  - *Persistent `/dev/uinput` gamepad slots (Linux Hub or Android TV -> Linux)*: After pairing (`sudo etherbus-service --pair <host-ip>`) and ensuring `uinput` is loaded (`sudo modprobe uinput`), stop `etherbus.service`, create `/var/lib/etherbus/state.json` as `root:root` mode `0600` if absent (`sudo install -m 0600 -o root -g root /dev/null /var/lib/etherbus/state.json`), add `config.gamepadSlots` (preserving any existing `favorites`, and replacing the example IP and `VID:PID` with your paired host and controller; add optional `"boundSerial"` when identical `VID:PID` controllers expose distinct USB serial numbers), then start `etherbus.service`:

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

Verify the virtual pad mounted cleanly with `grep -i "EtherBus Virtual Pad" /proc/bus/input/devices` and `journalctl -u etherbus.service -n 20`, confirm **STREAMING** on Android TV, and test live input with `evtest`.

### Release Integrity & Provenance

Every GitHub Release ships `SHA256SUMS.txt` and GitHub SLSA Build L2 provenance attestations:

```bash
gh attestation verify EtherBus-v<version>-win-x64-Setup.exe --repo daVinci2793/etherbus
```

## Platform Support & Gamepad Compatibility

| Platform | Role | Backends / Drivers | Packaging |
| --- | --- | --- | --- |
| **Windows 11 (x64)** | USB/IP Client + Persistent Gamepad Client | `usbip-win2` VHCI + `HIDMaestro` (UMDF2) | WiX v5 `Setup.exe`, `.msi`, Portable `.zip` |
| **Linux (x64 / arm64)** | USB/IP Client, USB/IP Host (`both`), Persistent Gamepad Client, + Headless `evdev` Gamepad Producer | Kernel `vhci_hcd`, `usbip-host`, `/dev/uinput`, `/dev/input/event*` (`EV_FF`) | Debian `.deb` (`systemd`, `etherbus-cli`), Docker |
| **Android TV / Shield** | USB/IP Host + UDP XInput Gamepad Producer | Native C `usbfs` JNI + Direct `UsbManager` | Signed R8 Release `.apk` |

### Gamepad Input -> Virtual Output Scope

| Path | Physical Input Supported | Virtual Output Emulated | Notes |
| --- | --- | --- | --- |
| **Android TV -> Windows 11** | USB XInput interfaces (`Class 255 / Subclass 93 / Protocol 1`) emitting standard 20-byte Xbox 360-style reports (`00 14 ...`) | Xbox 360, Xbox One/Series, DualSense, Switch Pro (`HIDMaestro` UMDF2, with rumble) | Physical DualSense/Switch USB controllers can still use raw USB/IP (`TCP 3240`). Windows XInput player indices (`P1`-`P4`) depend on other local controllers already plugged into the PC. Windows UI binds slots by `VID:PID`; identical models with distinct USB serials can set `"boundSerial"` in `%ProgramData%\EtherBus\state.json` (edit as Administrator with `EtherBusService` stopped, then restart; identical models without distinct USB serials cannot be assigned to separate slots simultaneously). Android's safety neutralizer clears held input after ~2 s with no USB report, so continuously polling XInput controllers work best. |
| **Android TV -> Linux** | USB XInput interfaces (`Class 255 / Subclass 93 / Protocol 1`) emitting standard 20-byte Xbox 360-style reports (`00 14 ...`) | Linux `/dev/uinput` gamepad with axes, buttons, D-pad, and `EV_FF` rumble | Runs under `etherbus.service`. Supports optional `"boundSerial"` for identical controllers with distinct USB serials, and shares the same ~2 s stale-held-input safety neutralizer. |
| **Linux Host -> Windows / Linux** | Physical USB and Bluetooth `/dev/input/event*` gamepads (`xpad`, `hid-playstation`, `hid-nintendo`, `hid-generic`) + raw USB/IP (`usbip-host`) | Xbox 360, Xbox One/Series, DualSense, Switch Pro (`HIDMaestro` UMDF2 on Windows) or `/dev/uinput` on Linux, with `EV_FF` rumble; raw USB/IP uses native OS drivers | Headless `evdev` streaming auto-discovers controllers with zero `hub.json` edits, reads USB serial numbers for multi-controller disambiguation, and normalizes button layouts across Linux kernel gamepad drivers. See [Linux gamepad streaming](docs/LINUX.md#headless-linux-gamepad-streaming-evdev---udp-3245). |

## Security & Network Boundary

- **USB/IP data plane (`TCP 3240`) and discovery (`TCP/UDP 3241`)**: Plaintext by protocol design. **Any peer that can reach `TCP 3240` can import an exported USB device without pairing**, and revoking a paired `TCP 3246` token revokes control access only. Run EtherBus on a trusted private LAN or over WireGuard/Tailscale, and restrict `TCP 3240` and `TCP/UDP 3241` with host firewall rules.
- **Control plane (`TCP 3246`)**: Pairing, remote host metrics, policy updates, and gamepad lease sync run over certificate-pinned TLS 1.2 / TLS 1.3 using single-use 6-digit pairing codes and per-client bearer tokens. See [Control pairing](docs/CONTROL-PAIRING.md).
- **Gamepad UDP stream (`UDP 3245`)**: Every 56-byte input frame and 36-byte reverse rumble frame carries a 128-bit truncated HMAC-SHA256 tag (`RFC 2104`) with monotonic sequence and session-epoch replay validation plus a configurable dead-man neutralizer (default 500 ms, evaluated every 100 ms). Payloads are authenticated rather than encrypted.
- **Privilege split**: The Windows desktop UI runs unprivileged (`asInvoker`) and talks to the Session 0 service over an ACL-restricted Named Pipe. Linux exposes its local Unix Domain Socket to members of the `etherbus` group (covering status/metrics queries and client-side pairing, USB, and gamepad IPC), while enforcing `root` (`uid == 0` via `SO_PEERCRED`) for the three Linux hub administration commands (`pair`, `peers revoke`, and `detach`).
- **Mass Storage safety**: Android TV and Linux Host Mass Storage (`0x08`) drives stay local by default and require explicit opt-in on the host before sharing.

Full threat model details live in [Security model](docs/SECURITY-MODEL.md).

## More Screenshots

### Windows Persistent Gamepad Slots (Live Input Tester & Rumble Bench)

<p>
  <img src="docs/assets/screenshots/windows-ui-gamepads.png" alt="EtherBus Windows 11 Persistent Gamepad Slots tab showing Xbox 360 and DualSense slots with expanded Live Input Tester, active sticks and buttons, Hz/drop telemetry, and 400 ms Rumble Bench" width="100%" />
  <br /><sub><b>Windows 11 Desktop UI (Gamepads)</b>: Persistent virtual slots mounted in Session 0 with inline 30 Hz Live Input Tester, profile-aware vector glyphs (Xbox 360 and DualSense), Hz/drop telemetry, and bounded 400 ms Rumble Bench.</sub>
</p>

### Windows Diagnostics & Peer Management

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/windows-ui-diagnostics.png" alt="EtherBus Windows 11 Diagnostics tab showing local service metrics, paired Linux and Android TV remote telemetry, and Copy Redacted Diagnostics" width="100%" />
      <br /><sub><b>Diagnostics</b>: Local service counters and named-pipe latency, remote host telemetry over TLS 3246, and one-click redacted export.</sub>
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/windows-ui-settings.png" alt="EtherBus Windows 11 Settings tab showing fingerprint-keyed Host Nicknames, Rename, Change IP migration, and About details" width="100%" />
      <br /><sub><b>Settings</b>: Fingerprint-keyed Host Nicknames (<code>Living Room RPi</code>, <code>Theater Shield TV</code>), verified one-click <code>Change IP</code> migration, and version details.</sub>
    </td>
  </tr>
</table>

### Android TV / NVIDIA Shield

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/android-tv-server.png" alt="EtherBus Android TV USB/IP Server tab" width="100%" />
      <br /><sub><b>Server tab</b>: Active USB/IP host, per-device policies, and USB permission controls.</sub>
    </td>
    <td width="50%" valign="top">
      <img src="docs/assets/screenshots/android-tv-gamepads.png" alt="EtherBus Android TV Persistent Virtual Gamepads tab" width="100%" />
      <br /><sub><b>Gamepad tab</b>: Lease sync status, slot state, and live input/rumble monitor.</sub>
    </td>
  </tr>
</table>

### Linux Headless Hub CLI (`etherbus-cli`)

```bash
sudo etherbus-cli status       # Node role, usbip-host driver health, TLS fingerprint, active attaches
sudo etherbus-cli devices      # Physical USB topology, policy decisions, kernel state, active client IP
sudo etherbus-cli pair         # Print TLS fingerprint and mint a single-use 6-digit pairing code
sudo etherbus-cli peers list   # List paired TCP 3246 clients (revoke with: sudo etherbus-cli peers revoke <id>)
sudo etherbus-cli metrics      # Snapshot of local counters, gauges, and latency histograms
```

<p>
  <img src="docs/assets/screenshots/linux-hub-cli.png" alt="Linux headless etherbus-cli v2.5.0 session on Debian 13 (arm64) over WireGuard showing synced evdev gamepad streaming, bound TCP 3240/3246 listeners, metrics, and zero-drop tshark capture summary" width="100%" />
  <br /><sub><b>Debian 13 (<code>arm64</code>) Headless Hub over WireGuard</b>: Anonymized <code>etherbus-cli v2.5.0</code> session paired with real <code>wg0</code> wire-capture metrics (12,467 frames across two controllers up to ~985 Hz, 0 drops, 0 out-of-order, 0 TCP retransmissions).</sub>
</p>

## Observability & Local Diagnostics

EtherBus emits zero network telemetry by default. Local diagnostics work offline with zero external dependencies:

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

- **OS-native logs**: Windows Service writes structured EventIds to Event Viewer (`Application` / `EtherBusService`) and native ETW (`EtherBus-Service`); Linux logs to `journald` (with optional JSON logs via `ETHERBUS_LOG_FORMAT=json`).
- **Opt-in OpenTelemetry + Grafana LGTM**: Configure an admin-owned `telemetry.json` (`%ProgramData%\EtherBus\telemetry.json` on Windows or `/etc/etherbus/telemetry.json` on Linux) with `"enabled": true` and `"otlpEndpoint": "http://127.0.0.1:4318"` (see [Observability and diagnostics](docs/LINUX.md#observability-and-diagnostics) for the full schema), then restart the service. From a source checkout root, start the bundled local Grafana LGTM stack (`127.0.0.1:3000`) with pre-provisioned EtherBus dashboards:

```bash
docker compose -f docker/observability/docker-compose.lgtm.yml up -d
```

<p>
  <img src="docs/assets/screenshots/observability-grafana.png" alt="Grafana LGTM telemetry captured from a 2-hour two-player co-op gaming session" width="100%" />
  <br /><sub><b>Opt-In Grafana LGTM Capture (Windows 11 Client)</b>: Real 2-hour two-player co-op session (~4.8M accepted UDP gamepad frames across 2 controllers peaking at 1.08 kp/s aggregate, 0 receiver-side frame rejections, force-feedback rumble activity, and rolling 2-minute IPC latency quantiles; the Linux USB/IP panel shows no data on a Windows client node).</sub>
</p>

## Architecture & Documentation

- **`EtherBus.Core` (.NET 10) & `android:core` (Kotlin JVM)**: Protocol codecs, USB descriptor parsing, lease state, and config validation, tested with xUnit and JUnit.
- **`EtherBus.Service`**: Background daemon (Windows Session 0 Service, Linux `systemd`, or portable sidecar) managing USB/IP, virtual gamepad slots, TLS `3246` control, and local IPC.
- **`EtherBus.UI`**: Windows 11 Fluent WPF desktop client (`asInvoker`, PerMonitorV2 DPI awareness). Interactive controls expose UI Automation names for screen readers.
- **Android TV App**: Kotlin + Jetpack Compose TV UI paired with a native C `usbfs` JNI bridge (`usbfs_bridge.c`) and direct `UsbManager` XInput streamer.

Further reading: [Architecture](docs/ARCHITECTURE.md) · [Control pairing](docs/CONTROL-PAIRING.md) · [Security model](docs/SECURITY-MODEL.md) · [Linux operation](docs/LINUX.md) · [Packaging](docs/PACKAGING.md)

## Development (`dev.ps1`)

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

`.editorconfig` and `windows/Directory.Build.props` enforce code style and analyzers during build (`EnforceCodeStyleInBuild`). Local Windows packaging (`win-publish`, `win-msi`, `win-bundle`) expects the release-pinned `HIDMaestro.Core.dll` (`v2.4.2`) staged under `.tools\hidmaestro\HIDMaestro.Core.dll` (see [Release process](docs/RELEASE.md)). Android `dev.ps1` tasks expect JDK 21 under `.tools\jdk\<jdk-folder>` and the Android SDK (platform, build-tools, platform-tools, and NDK/CMake) under `.tools\android-sdk`, and run pinned Spotless/ktfmt checks targeting JVM 17 bytecode.

## License & Attribution

Licensed under **GNU GPL v3.0** (see [LICENSE](LICENSE)). Third-party components and their license texts are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Fork and architectural continuation of [USBAnywhere](https://github.com/oscarlosu-lab/USBAnywhere) and [USBAnywhere-Android](https://github.com/oscarlosu-lab/USBAnywhere-Android) by SnakeFoxu (`oscarlosu-lab`). Uses [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) (MIT), `usbip-win2` (BSD-2-Clause), and WPF-UI (MIT).
